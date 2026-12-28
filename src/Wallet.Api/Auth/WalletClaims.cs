using System.Globalization;
using System.Security.Claims;

namespace Wallet.Api.Auth;

/// <summary>The scheme, claims, roles and policies of API key authentication.</summary>
public static class WalletClaims
{
    /// <summary>The authentication scheme name. It is also the <c>WWW-Authenticate</c> value of a 401.</summary>
    public const string Scheme = "ApiKey";

    /// <summary>The internal id of the calling client (api_clients.client_id).</summary>
    public const string ClientId = "wallet:client_id";

    /// <summary>The public id of the calling client (api_clients.public_id).</summary>
    public const string ClientPublicId = "wallet:client_public_id";

    /// <summary>The public id of the key the caller sent (api_keys.public_id).</summary>
    public const string KeyId = "wallet:key_id";

    /// <summary>The policy of the wallet and transfer routes.</summary>
    public const string StorePolicy = "Store";

    /// <summary>The policy of the admin routes.</summary>
    public const string AdminPolicy = "Admin";

    /// <summary>The <see cref="ClaimTypes.Role"/> value of a store client.</summary>
    public const string StoreRole = "store";

    /// <summary>The <see cref="ClaimTypes.Role"/> value of an admin client.</summary>
    public const string AdminRole = "admin";

    /// <summary>Returns the calling client's id from its claims.</summary>
    /// <exception cref="InvalidOperationException">The caller has no client id claim.</exception>
    public static long GetClientId(this ClaimsPrincipal user)
    {
        var value = user.FindFirst(ClientId)?.Value
            ?? throw new InvalidOperationException($"The caller has no '{ClientId}' claim.");
        return long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
