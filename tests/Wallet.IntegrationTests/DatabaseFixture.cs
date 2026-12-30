using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wallet.Core.Abstractions;
using Wallet.Core.Security;

namespace Wallet.IntegrationTests;

/// <summary>
/// Boots the API in-memory against a dedicated <c>WalletDb_Test</c> database and runs the
/// migrations (the app does this on startup). When SQL Server is not reachable the fixture stays
/// unavailable and the tests skip instead of failing, so the suite is green without a database.
/// </summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    private const string Server = "127.0.0.1,1433";
    private const string TestDatabase = "WalletDb_Test";

    // The least-privilege runtime login created by migration 006. Tests run the API against it so the
    // EXECUTE grants are exercised for real, while migrations still run under the admin login.
    private const string AppUser = "wallet_app";
    private const string AppPassword = "WalletApp!Dev2026";

    private WebApplicationFactory<Program>? _factory;

    public bool Available { get; private set; }

    /// <summary>The privileged connection used for migrations and test setup.</summary>
    public string MigrationConnectionString { get; private set; } = string.Empty;

    /// <summary>The connection the API uses at runtime.</summary>
    public string RuntimeConnectionString { get; private set; } = string.Empty;

    /// <summary>True when the runtime connection is the least-privilege wallet_app login.</summary>
    public bool RuntimeIsWalletApp { get; private set; }

    public string SkipReason { get; private set; } = string.Empty;

    public IServiceProvider Services =>
        _factory?.Services ?? throw new InvalidOperationException("The database is not available.");

    /// <summary>
    /// An HTTP client bound to the in-memory API, for tests that exercise the HTTP pipeline. It sends
    /// <paramref name="apiKey"/> in the <c>X-Api-Key</c> header, or no key when it is null.
    /// </summary>
    public HttpClient CreateClient(string? apiKey)
    {
        var client = (_factory ?? throw new InvalidOperationException("The database is not available.")).CreateClient();
        if (apiKey is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(ApiKeyFormat.HeaderName, apiKey);
        }

        return client;
    }

    public async Task InitializeAsync()
    {
        var migrationConnection = ResolveConnectionString();
        if (migrationConnection is null)
        {
            SkipReason = "No SA password found. Set MSSQL_SA_PASSWORD or WALLET_TEST_CONNECTION, or create .env.";
            return;
        }

        if (!await ServerIsReachableAsync(migrationConnection))
        {
            SkipReason = $"SQL Server is not reachable at {Server}. Start it with 'docker compose up -d'.";
            return;
        }

        // Migrations run under the admin login; the API's runtime data access runs under wallet_app.
        // When an explicit test connection is supplied we reuse it for both, since we cannot assume
        // wallet_app exists on that target.
        RuntimeIsWalletApp = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WALLET_TEST_CONNECTION"));
        var runtimeConnection =
            !RuntimeIsWalletApp
                ? migrationConnection
                : new SqlConnectionStringBuilder(migrationConnection)
                {
                    UserID = AppUser,
                    Password = AppPassword,
                }.ConnectionString;

        // Startup runs EnsureDatabaseExistsAsync + migrations against WalletDb_Test.
        MigrationConnectionString = migrationConnection;
        RuntimeConnectionString = runtimeConnection;
        _factory = new WalletApiFactory(runtimeConnection, migrationConnection);
        _ = _factory.Services;
        Available = true;
    }

    /// <summary>Runs <c>usp_BootstrapAdminKey</c> on the migration connection and returns the raw admin key.</summary>
    public async Task<string> BootstrapAdminKeyAsync()
    {
        await using var connection = new SqlConnection(MigrationConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "dbo.usp_BootstrapAdminKey";
        command.CommandType = System.Data.CommandType.StoredProcedure;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Creates a store client with a unique name and one key.</summary>
    public async Task<TestStore> CreateStoreAsync(string namePrefix)
    {
        using var scope = Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IApiKeyRepository>();
        var client = await repository.CreateClientAsync($"{namePrefix}-{Guid.NewGuid():N}", ClientRole.Store);
        var key = await repository.IssueKeyAsync(client.PublicId);

        await using var connection = new SqlConnection(MigrationConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT client_id FROM dbo.api_clients WHERE public_id = @public_id";
        command.Parameters.Add("@public_id", System.Data.SqlDbType.UniqueIdentifier).Value = client.PublicId;
        var clientId = (long)(await command.ExecuteScalarAsync())!;

        return new TestStore(client.PublicId, clientId, key.RawKey);
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        return Task.CompletedTask;
    }

    private static string? ResolveConnectionString()
    {
        var explicitConnection = Environment.GetEnvironmentVariable("WALLET_TEST_CONNECTION");
        if (!string.IsNullOrWhiteSpace(explicitConnection))
        {
            return explicitConnection;
        }

        var password = Environment.GetEnvironmentVariable("MSSQL_SA_PASSWORD") ?? ReadPasswordFromEnvFile();
        if (string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        return new SqlConnectionStringBuilder
        {
            DataSource = Server,
            InitialCatalog = TestDatabase,
            UserID = "sa",
            Password = password,
            TrustServerCertificate = true,
            Encrypt = false,
        }.ConnectionString;
    }

    // Reads MSSQL_SA_PASSWORD from the repo's .env so `dotnet test` works right after `docker compose up`.
    private static string? ReadPasswordFromEnvFile()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var envPath = Path.Combine(dir.FullName, ".env");
            if (!File.Exists(envPath))
            {
                continue;
            }

            foreach (var line in File.ReadAllLines(envPath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("MSSQL_SA_PASSWORD=", StringComparison.Ordinal))
                {
                    return trimmed["MSSQL_SA_PASSWORD=".Length..].Trim();
                }
            }
        }

        return null;
    }

    private static async Task<bool> ServerIsReachableAsync(string connectionString)
    {
        var master = new SqlConnectionStringBuilder(connectionString)
        {
            InitialCatalog = "master",
            ConnectTimeout = 3,
        }.ConnectionString;

        // SQL Server under emulation can take a while to accept logins after the container starts.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                await using var connection = new SqlConnection(master);
                await connection.OpenAsync();
                return true;
            }
            catch (SqlException)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }

        return false;
    }

    private sealed class WalletApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _runtimeConnectionString;
        private readonly string _migrationConnectionString;

        public WalletApiFactory(string runtimeConnectionString, string migrationConnectionString)
        {
            _runtimeConnectionString = runtimeConnectionString;
            _migrationConnectionString = migrationConnectionString;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["WalletDatabase:ConnectionString"] = _runtimeConnectionString,
                    ["WalletDatabase:MigrationConnectionString"] = _migrationConnectionString,
                }));
        }
    }
}

public sealed record TestStore(Guid PublicId, long ClientId, string ApiKey);

[CollectionDefinition(Name)]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
    public const string Name = "database";
}
