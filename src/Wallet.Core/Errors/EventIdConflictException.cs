namespace Wallet.Core.Errors;

/// <summary>
/// Raised when an event id was already used for a different request: another wallet, amount,
/// currency, kind or refundable flag, or only one half of a transfer. A replay must be the exact
/// same request, so this is a conflict and nothing is applied.
/// </summary>
public sealed class EventIdConflictException : Exception
{
    public EventIdConflictException(Guid eventId)
        : base($"Event id '{eventId}' was already used for a different operation.")
    {
        EventId = eventId;
    }

    public Guid EventId { get; }
}
