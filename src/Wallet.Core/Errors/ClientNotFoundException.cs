namespace Wallet.Core.Errors;

/// <summary>
/// Raised when an operation targets an API client that does not exist.
/// </summary>
public sealed class ClientNotFoundException : Exception
{
    public ClientNotFoundException(Guid publicId)
        : base($"Client '{publicId}' was not found.")
    {
        PublicId = publicId;
    }

    public Guid PublicId { get; }
}
