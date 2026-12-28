using System.Globalization;
using System.Security.Claims;

namespace Wallet.Api.Auth;

/// <summary>The claims the API key handler puts on an authenticated caller.</summary>
public static class WalletClaims
{
    /// <summary>The internal id of the calling client (api_clients.client_id).</summary>
    public const string ClientId = "wallet:client_id";

    /// <summary>Returns the calling client's id from its claims.</summary>
    /// <exception cref="InvalidOperationException">The caller has no client id claim.</exception>
    public static long GetClientId(this ClaimsPrincipal user)
    {
        var value = user.FindFirst(ClientId)?.Value
            ?? throw new InvalidOperationException($"The caller has no '{ClientId}' claim.");
        return long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
