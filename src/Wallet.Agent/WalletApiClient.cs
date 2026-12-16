using System.ComponentModel;
using System.Net.Http.Json;

namespace Wallet.Agent;

/// <summary>Typed client for the Wallet.Api endpoints the agent is allowed to call.</summary>
public sealed class WalletApiClient(HttpClient http)
{
    [Description("Checks the wallet's available balance, per currency.")]
    public async Task<IReadOnlyList<WalletBalance>> GetBalances(
        [Description("The wallet's ID (GUID).")] Guid walletId)
    {
        var balances = await http.GetFromJsonAsync<WalletBalance[]>($"wallets/{walletId}/balances");
        return balances ?? [];
    }
}

/// <summary>One currency's available balance, as returned by the wallet API.</summary>
public sealed record WalletBalance(string Currency, decimal Available);
