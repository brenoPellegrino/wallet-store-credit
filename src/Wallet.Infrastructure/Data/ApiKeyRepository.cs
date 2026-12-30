using System.Data;
using Microsoft.Data.SqlClient;
using Wallet.Core.Abstractions;
using Wallet.Core.Errors;
using Wallet.Core.Models;
using Wallet.Core.Security;

namespace Wallet.Infrastructure.Data;

/// <summary>
/// Raw ADO.NET data access for API clients and keys. Every call is a stored procedure.
/// Keys are always looked up by the parsed key id, never by the raw key text.
/// </summary>
public sealed class ApiKeyRepository : IApiKeyRepository
{
    // Custom error numbers the procedures THROW.
    private const int DuplicateClientNameError = 50010;
    private const int ClientNotFoundError = 50011;
    private const int KeyNotFoundError = 50012;

    private readonly ISqlConnectionFactory _connectionFactory;

    public ApiKeyRepository(ISqlConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<ApiKeyAuthRecord?> GetForAuthAsync(Guid keyId, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.CreateOpenAsync(ct);
        await using var command = Procedure(connection, "dbo.usp_GetApiKeyForAuth");
        command.Parameters.Add("@key_public_id", SqlDbType.UniqueIdentifier).Value = keyId;

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new ApiKeyAuthRecord(
            reader.GetInt64(reader.GetOrdinal("client_id")),
            reader.GetGuid(reader.GetOrdinal("client_public_id")),
            (ClientRole)reader.GetByte(reader.GetOrdinal("role")),
            (byte[])reader["secret_hash"],
            reader.GetBoolean(reader.GetOrdinal("is_revoked")));
    }

    public async Task<ApiClient> CreateClientAsync(string name, ClientRole role, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.CreateOpenAsync(ct);
        await using var command = Procedure(connection, "dbo.usp_CreateApiClient");
        command.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = name;
        command.Parameters.Add("@role", SqlDbType.TinyInt).Value = (byte)role;

        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return ReadClient(reader);
        }
        catch (SqlException ex) when (ex.Number == DuplicateClientNameError)
        {
            throw new DuplicateClientNameException(name);
        }
    }

    public async Task<IReadOnlyList<ApiClient>> ListClientsAsync(CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.CreateOpenAsync(ct);
        await using var command = Procedure(connection, "dbo.usp_ListApiClients");

        var clients = new List<ApiClient>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            clients.Add(ReadClient(reader));
        }

        return clients;
    }

    public async Task<IssuedApiKey> IssueKeyAsync(Guid clientPublicId, CancellationToken ct = default)
    {
        var secret = ApiKeyFormat.NewSecret();

        await using var connection = await _connectionFactory.CreateOpenAsync(ct);
        await using var command = Procedure(connection, "dbo.usp_IssueApiKey");
        command.Parameters.Add("@client_public_id", SqlDbType.UniqueIdentifier).Value = clientPublicId;
        command.Parameters.Add("@secret_hash", SqlDbType.Binary, 32).Value = ApiKeyFormat.Hash(secret);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var info = ReadKeyInfo(reader);
            return new IssuedApiKey(info, ApiKeyFormat.Format(info.KeyId, secret));
        }
        catch (SqlException ex) when (ex.Number == ClientNotFoundError)
        {
            throw new ClientNotFoundException(clientPublicId);
        }
    }

    public async Task<IReadOnlyList<ApiKeyInfo>> ListKeysAsync(Guid clientPublicId, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.CreateOpenAsync(ct);
        await using var command = Procedure(connection, "dbo.usp_ListApiKeys");
        command.Parameters.Add("@client_public_id", SqlDbType.UniqueIdentifier).Value = clientPublicId;

        try
        {
            var keys = new List<ApiKeyInfo>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                keys.Add(ReadKeyInfo(reader));
            }

            return keys;
        }
        catch (SqlException ex) when (ex.Number == ClientNotFoundError)
        {
            throw new ClientNotFoundException(clientPublicId);
        }
    }

    public async Task RevokeKeyAsync(Guid keyId, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.CreateOpenAsync(ct);
        await using var command = Procedure(connection, "dbo.usp_RevokeApiKey");
        command.Parameters.Add("@key_public_id", SqlDbType.UniqueIdentifier).Value = keyId;

        try
        {
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex) when (ex.Number == KeyNotFoundError)
        {
            throw new ApiKeyNotFoundException(keyId);
        }
    }

    private static SqlCommand Procedure(SqlConnection connection, string name)
    {
        var command = connection.CreateCommand();
        command.CommandText = name;
        command.CommandType = CommandType.StoredProcedure;
        return command;
    }

    private static ApiClient ReadClient(SqlDataReader reader) =>
        new(
            reader.GetGuid(reader.GetOrdinal("public_id")),
            reader.GetString(reader.GetOrdinal("name")),
            (ClientRole)reader.GetByte(reader.GetOrdinal("role")),
            reader.GetDateTime(reader.GetOrdinal("created_at_utc")));

    private static ApiKeyInfo ReadKeyInfo(SqlDataReader reader)
    {
        var revokedOrdinal = reader.GetOrdinal("revoked_at_utc");
        return new ApiKeyInfo(
            reader.GetGuid(reader.GetOrdinal("key_id")),
            reader.GetGuid(reader.GetOrdinal("client_public_id")),
            reader.GetDateTime(reader.GetOrdinal("created_at_utc")),
            reader.IsDBNull(revokedOrdinal) ? null : reader.GetDateTime(revokedOrdinal));
    }
}
