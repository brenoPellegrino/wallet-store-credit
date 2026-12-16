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

    [Description("Lists the wallet's transaction history: every credit and debit, newest last.")]
    public async Task<IReadOnlyList<WalletStatementEntry>> GetStatement(
        [Description("The wallet's ID (GUID).")] Guid walletId)
    {
        var entries = await http.GetFromJsonAsync<WalletStatementEntry[]>($"wallets/{walletId}/statement");
        return entries ?? [];
    }
}

/// <summary>One currency's available balance, as returned by the wallet API.</summary>
public sealed record WalletBalance(string Currency, decimal Available);

/// <summary>One movement on a wallet statement, as returned by the wallet API. Amount is always positive; the sign is in Type.</summary>
public sealed record WalletStatementEntry(
    string Type,
    long EntryId,
    Guid EventId,
    decimal Amount,
    string Currency,
    DebitKind? Kind,
    DateTime CreatedAtUtc);

/// <summary>Mirrors Wallet.Core.DebitKind; set only when Type is a debit.</summary>
public enum DebitKind
{
    Spend = 1,
    Withdrawal = 2,
}
