namespace Wallet.Core.Errors;

/// <summary>
/// Raised when a client is created with a name that is already taken.
/// </summary>
public sealed class DuplicateClientNameException : Exception
{
    public DuplicateClientNameException(string name)
        : base($"A client named '{name}' already exists.")
    {
        Name = name;
    }

    public string Name { get; }
}
