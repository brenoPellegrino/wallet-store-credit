using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Wallet.Core.Abstractions;
using Wallet.Core.Security;

namespace Wallet.Api.Auth;

/// <summary>Options of the API key scheme. It has no settings of its own yet.</summary>
public sealed class ApiKeyOptions : AuthenticationSchemeOptions
{
}

/// <summary>
/// Authenticates a caller from the <c>X-Api-Key</c> header. The key is looked up by its public id
/// only, then the secret is checked against the stored hash in fixed time.
/// </summary>
/// <remarks>
/// Every failure (no key, malformed, unknown, wrong secret, revoked) ends in the same 401 so a
/// caller cannot tell them apart. Logs carry the key id when it parsed, never the raw value.
/// </remarks>
public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyOptions>
{
    private const string ProblemContentType = "application/problem+json";

    private readonly IApiKeyRepository _keys;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<ApiKeyOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IApiKeyRepository keys)
        : base(options, logger, encoder)
    {
        _keys = keys;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(ApiKeyFormat.HeaderName, out var values) || values.Count == 0)
        {
            return AuthenticateResult.NoResult();
        }

        if (values.Count > 1)
        {
            Logger.LogInformation("API key rejected: the {Header} header was sent {Count} times.", ApiKeyFormat.HeaderName, values.Count);
            return AuthenticateResult.Fail("More than one API key was sent.");
        }

        if (!ApiKeyFormat.TryParse(values[0], out var parsed))
        {
            Logger.LogInformation("API key rejected: malformed.");
            return AuthenticateResult.Fail("Malformed API key.");
        }

        var record = await _keys.GetForAuthAsync(parsed.KeyId, Context.RequestAborted);
        if (record is null)
        {
            Logger.LogInformation("API key {KeyId} rejected: unknown key.", parsed.KeyId);
            return AuthenticateResult.Fail("Unknown API key.");
        }

        if (record.IsRevoked)
        {
            Logger.LogInformation("API key {KeyId} of client {ClientPublicId} rejected: revoked.", parsed.KeyId, record.ClientPublicId);
            return AuthenticateResult.Fail("Revoked API key.");
        }

        if (!ApiKeyFormat.Matches(parsed.Secret, record.SecretHash))
        {
            Logger.LogInformation("API key {KeyId} of client {ClientPublicId} rejected: wrong secret.", parsed.KeyId, record.ClientPublicId);
            return AuthenticateResult.Fail("Wrong API key secret.");
        }

        var role = record.Role switch
        {
            ClientRole.Store => WalletClaims.StoreRole,
            ClientRole.Admin => WalletClaims.AdminRole,
            _ => null,
        };
        if (role is null)
        {
            Logger.LogInformation("API key {KeyId} of client {ClientPublicId} rejected: unknown role {Role}.", parsed.KeyId, record.ClientPublicId, (int)record.Role);
            return AuthenticateResult.Fail("Unknown client role.");
        }

        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(WalletClaims.ClientId, record.ClientId.ToString(CultureInfo.InvariantCulture)),
                new Claim(WalletClaims.ClientPublicId, record.ClientPublicId.ToString()),
                new Claim(WalletClaims.KeyId, parsed.KeyId.ToString()),
                new Claim(ClaimTypes.Role, role),
            },
            Scheme.Name);

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <summary>Writes the one 401 every failure gets, whatever the reason was.</summary>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers[HeaderNames.WWWAuthenticate] = WalletClaims.Scheme;
        return WriteProblemAsync(new ProblemDetails
        {
            Type = "https://tools.ietf.org/html/rfc9110#section-15.5.2",
            Title = "Unauthorized",
            Status = StatusCodes.Status401Unauthorized,
            Detail = $"Send a valid API key in the {ApiKeyFormat.HeaderName} header.",
        });
    }

    /// <summary>Writes a 403 for a valid key whose role cannot use the route.</summary>
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return WriteProblemAsync(new ProblemDetails
        {
            Type = "https://tools.ietf.org/html/rfc9110#section-15.5.4",
            Title = "Forbidden",
            Status = StatusCodes.Status403Forbidden,
            Detail = "This API key cannot use this route.",
        });
    }

    private Task WriteProblemAsync(ProblemDetails problem) =>
        Response.WriteAsJsonAsync(problem, options: null, contentType: ProblemContentType, Context.RequestAborted);
}
