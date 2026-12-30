using Wallet.Core.Security;

namespace Wallet.Core.Models;

/// <summary>A store or admin client as the admin API exposes it.</summary>
public sealed record ApiClient(Guid PublicId, string Name, ClientRole Role, DateTime CreatedAtUtc);

/// <summary>Metadata of one API key. It never carries the secret hash or the raw key.</summary>
public sealed record ApiKeyInfo(Guid KeyId, Guid ClientPublicId, DateTime CreatedAtUtc, DateTime? RevokedAtUtc);

/// <summary>What the auth handler needs to check a key: the owner, the role and the stored hash.</summary>
public sealed record ApiKeyAuthRecord(
    long ClientId,
    Guid ClientPublicId,
    ClientRole Role,
    byte[] SecretHash,
    bool IsRevoked);

/// <summary>A newly issued key. <see cref="RawKey"/> is shown once and never stored.</summary>
public sealed record IssuedApiKey(ApiKeyInfo Info, string RawKey);
