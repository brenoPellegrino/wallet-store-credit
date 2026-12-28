using Wallet.Core.Models;
using Wallet.Core.Security;

namespace Wallet.Core.Abstractions;

/// <summary>
/// Data access for API clients and keys. Every call goes through a stored procedure.
/// </summary>
public interface IApiKeyRepository
{
    /// <summary>Finds a key by its public id. Returns <c>null</c> when no such key exists.</summary>
    Task<ApiKeyAuthRecord?> GetForAuthAsync(Guid keyId, CancellationToken ct = default);

    /// <exception cref="Errors.DuplicateClientNameException">A client with this name already exists.</exception>
    Task<ApiClient> CreateClientAsync(string name, ClientRole role, CancellationToken ct = default);

    Task<IReadOnlyList<ApiClient>> ListClientsAsync(CancellationToken ct = default);

    /// <exception cref="Errors.ClientNotFoundException">The client does not exist.</exception>
    Task<IssuedApiKey> IssueKeyAsync(Guid clientPublicId, CancellationToken ct = default);

    /// <exception cref="Errors.ClientNotFoundException">The client does not exist.</exception>
    Task<IReadOnlyList<ApiKeyInfo>> ListKeysAsync(Guid clientPublicId, CancellationToken ct = default);

    /// <summary>Revokes a key. Revoking a key that is already revoked does nothing.</summary>
    /// <exception cref="Errors.ApiKeyNotFoundException">The key does not exist.</exception>
    Task RevokeKeyAsync(Guid keyId, CancellationToken ct = default);
}
