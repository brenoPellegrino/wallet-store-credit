using Microsoft.OpenApi.Models;
using Wallet.Api.Auth;
using Wallet.Core.Security;
using Wallet.Infrastructure;
using Wallet.Infrastructure.Migrations;

var builder = WebApplication.CreateBuilder(args);

// Services
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    // Lets the Swagger UI send an API key with every request.
    var apiKey = new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.ApiKey,
        In = ParameterLocation.Header,
        Name = ApiKeyFormat.HeaderName,
        Description = "API key: wsk_<key id>_<secret>",
        Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = WalletClaims.Scheme },
    };
    options.AddSecurityDefinition(WalletClaims.Scheme, apiKey);
    options.AddSecurityRequirement(new OpenApiSecurityRequirement { [apiKey] = Array.Empty<string>() });
});

// Return errors as RFC 7807 ProblemDetails (validation failures, and unhandled errors in production).
builder.Services.AddProblemDetails();

// Infrastructure: ADO.NET connection factory, migration runner and the wallet repository.
builder.Services.AddWalletInfrastructure(builder.Configuration);

// API key authentication, the Store and Admin policies and a fallback that locks every other endpoint.
builder.Services.AddApiKeyAuth();

var app = builder.Build();

// Apply any pending schema migrations before serving traffic.
using (var scope = app.Services.CreateScope())
{
    var migrator = scope.ServiceProvider.GetRequiredService<IDatabaseMigrator>();
    var applied = await migrator.MigrateAsync();
    if (applied.Count > 0)
    {
        app.Logger.LogInformation("Applied {Count} migration(s): {Scripts}", applied.Count, string.Join(", ", applied));
    }
}

// HTTP pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    // In production, turn unhandled exceptions into a ProblemDetails response instead of leaking details.
    app.UseExceptionHandler();
}

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Run();

// Exposed so the integration test project can reference the API host with WebApplicationFactory<Program>.
public partial class Program { }
