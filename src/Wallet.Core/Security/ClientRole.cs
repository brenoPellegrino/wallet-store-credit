namespace Wallet.Core.Security;

/// <summary>
/// The role an API client acts in. The values match <c>api_clients.role</c> in the database.
/// </summary>
public enum ClientRole : byte
{
    /// <summary>A store client. It can use wallet and transfer routes for its own wallets.</summary>
    Store = 1,

    /// <summary>An admin client. It can use <c>/admin</c> routes only.</summary>
    Admin = 2,
}
