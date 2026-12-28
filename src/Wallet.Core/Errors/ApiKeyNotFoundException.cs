namespace Wallet.Core.Errors;

/// <summary>
/// Raised when an operation targets an API key that does not exist.
/// </summary>
public sealed class ApiKeyNotFoundException : Exception
{
    public ApiKeyNotFoundException(Guid keyId)
        : base($"API key '{keyId}' was not found.")
    {
        KeyId = keyId;
    }

    public Guid KeyId { get; }
}
