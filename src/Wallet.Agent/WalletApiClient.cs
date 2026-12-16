using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;

namespace Wallet.Agent;

/// <summary>
/// Typed client for the Wallet.Api endpoints the agent is allowed to call. <paramref name="sourceWalletId"/> is
/// the wallet this agent instance is allowed to move money out of; it comes from the host, never from the model,
/// so <see cref="Transfer"/> doesn't expose it as a tool parameter.
/// </summary>
public sealed class WalletApiClient(HttpClient http, Guid sourceWalletId)
{
    private const decimal MaxTransferAmount = 1000m;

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

    [Description("Transfers money out of the user's own wallet into another wallet. Requires human approval before it runs.")]
    public async Task<string> Transfer(
        [Description("The destination wallet's ID (GUID).")] Guid destinationWalletId,
        [Description("The amount to send.")] decimal amount,
        [Description("Three-letter currency code, e.g. USD.")] string currency)
    {
        if (amount <= 0)
        {
            return "Transfer rejected: the amount must be greater than zero.";
        }

        if (amount > MaxTransferAmount)
        {
            return $"Transfer rejected: {amount} {currency} is over the {MaxTransferAmount} {currency} limit for this agent.";
        }

        if (destinationWalletId == sourceWalletId)
        {
            return "Transfer rejected: source and destination must be different wallets.";
        }

        var request = new TransferRequestBody(Guid.NewGuid(), sourceWalletId, destinationWalletId, amount, currency);
        var httpResponse = await http.PostAsJsonAsync("transfers", request);

        if (httpResponse.StatusCode == HttpStatusCode.NotFound)
        {
            return "Transfer failed: the destination wallet does not exist.";
        }

        if (httpResponse.StatusCode == HttpStatusCode.Conflict)
        {
            return "Transfer failed: the source wallet does not have enough balance.";
        }

        httpResponse.EnsureSuccessStatusCode();
        var result = await httpResponse.Content.ReadFromJsonAsync<TransferResult>()
            ?? throw new InvalidOperationException("Wallet.Api returned an empty transfer response.");

        return result.Replayed
            ? $"This transfer was already completed earlier: {result.Amount} {result.Currency} sent to wallet {result.DestinationWalletId}."
            : $"Transfer completed: {result.Amount} {result.Currency} sent to wallet {result.DestinationWalletId}.";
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

/// <summary>Request body for POST /transfers. EventId is the idempotency key for the whole move.</summary>
public sealed record TransferRequestBody(
    Guid EventId,
    Guid SourceWalletId,
    Guid DestinationWalletId,
    decimal Amount,
    string Currency);

/// <summary>Response from POST /transfers, as returned by the wallet API.</summary>
public sealed record TransferResult(
    Guid EventId,
    Guid SourceWalletId,
    Guid DestinationWalletId,
    decimal Amount,
    string Currency,
    bool Replayed);
