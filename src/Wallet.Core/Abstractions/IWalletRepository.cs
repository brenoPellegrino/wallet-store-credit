using Wallet.Core.Models;

namespace Wallet.Core.Abstractions;

/// <summary>
/// The data access contract for wallets. Reads (wallet lookup, balances) are hand-written SQL;
/// every write goes through a stored procedure. The implementation lives in the infrastructure
/// layer over raw ADO.NET.
/// </summary>
/// <remarks>
/// Every method takes the calling client's id first. A wallet that belongs to another client is
/// treated exactly like a wallet that does not exist.
/// </remarks>
public interface IWalletRepository
{
    /// <summary>Creates a new, active wallet owned by the client and returns it.</summary>
    Task<WalletAccount> CreateWalletAsync(
        long clientId,
        string userId,
        string? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the client's active wallet with the given public id, or <c>null</c> if it does not exist,
    /// is deleted or belongs to another client.
    /// </summary>
    Task<WalletAccount?> GetWalletAsync(
        long clientId,
        Guid publicId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a credit bag to a wallet through <c>usp_CreditWallet</c>. Replaying a request with an
    /// <see cref="CreditRequest.EventId"/> that was already applied returns the existing bag with
    /// <see cref="CreditReceipt.Replayed"/> set, and adds nothing.
    /// </summary>
    /// <exception cref="Errors.WalletNotFoundException">The wallet does not exist, is deleted or belongs to another client.</exception>
    Task<CreditReceipt> CreditAsync(
        long clientId,
        Guid walletPublicId,
        CreditRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the wallet's available balance per currency at <paramref name="asOfUtc"/>,
    /// counting only bags that have not expired.
    /// </summary>
    Task<IReadOnlyList<CurrencyBalance>> GetBalancesAsync(
        long clientId,
        Guid walletPublicId,
        DateTime asOfUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Spends from a wallet through <c>usp_DebitWallet</c>, drawing from bags oldest-expiring first.
    /// Replaying an <see cref="DebitRequest.EventId"/> that was already applied returns the existing
    /// debit with <see cref="DebitReceipt.Replayed"/> set, and spends nothing.
    /// </summary>
    /// <exception cref="Errors.WalletNotFoundException">The wallet does not exist, is deleted or belongs to another client.</exception>
    /// <exception cref="Errors.InsufficientFundsException">The wallet cannot cover the amount.</exception>
    Task<DebitReceipt> DebitAsync(
        long clientId,
        Guid walletPublicId,
        DebitRequest request,
        DateTime asOfUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the wallet's movements (credits and debits) in time order.</summary>
    /// <exception cref="Errors.WalletNotFoundException">The wallet does not exist, is deleted or belongs to another client.</exception>
    Task<IReadOnlyList<StatementEntry>> GetStatementAsync(
        long clientId,
        Guid walletPublicId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves money from one wallet to another in a single transaction: a debit from the source and a
    /// credit to the destination either both commit or both roll back. Idempotent on
    /// <see cref="TransferRequest.EventId"/>.
    /// </summary>
    /// <exception cref="Errors.WalletNotFoundException">The source or destination does not exist, is deleted or belongs to another client.</exception>
    /// <exception cref="Errors.InsufficientFundsException">The source cannot cover the amount.</exception>
    Task<TransferReceipt> TransferAsync(
        long clientId,
        Guid sourcePublicId,
        Guid destinationPublicId,
        TransferRequest request,
        DateTime asOfUtc,
        CancellationToken cancellationToken = default);
}
