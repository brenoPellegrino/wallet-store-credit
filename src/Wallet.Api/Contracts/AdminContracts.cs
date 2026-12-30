using System.ComponentModel.DataAnnotations;

namespace Wallet.Api.Contracts;

/// <summary>Request body for creating an API client. <c>Role</c> is <c>store</c> or <c>admin</c>.</summary>
public sealed record CreateClientRequest(
    [Required, StringLength(100, MinimumLength = 1)] string Name,
    [Required] string Role);

/// <summary>An API client as returned by the admin API.</summary>
public sealed record ClientResponse(Guid ClientId, string Name, string Role, DateTime CreatedAtUtc);

/// <summary>A key as listed by the admin API. It never carries the raw key or the hash.</summary>
public sealed record ApiKeyResponse(Guid KeyId, DateTime CreatedAtUtc, DateTime? RevokedAtUtc);

/// <summary>A newly issued key. This is the only response that holds the raw key.</summary>
public sealed record IssuedApiKeyResponse(Guid KeyId, DateTime CreatedAtUtc, string ApiKey);
