using Microsoft.AspNetCore.Authorization;

namespace Wallet.Api.Auth;

public static class AuthServiceCollectionExtensions
{
    /// <summary>
    /// Registers API key authentication as the default scheme, the Store and Admin role policies and
    /// a fallback policy, so any endpoint without its own policy still needs an authenticated caller.
    /// </summary>
    public static IServiceCollection AddApiKeyAuth(this IServiceCollection services)
    {
        services
            .AddAuthentication(WalletClaims.Scheme)
            .AddScheme<ApiKeyOptions, ApiKeyAuthenticationHandler>(WalletClaims.Scheme, _ => { });

        services.AddAuthorization(options =>
        {
            options.AddPolicy(WalletClaims.StorePolicy, policy => policy
                .RequireAuthenticatedUser()
                .RequireRole(WalletClaims.StoreRole));

            options.AddPolicy(WalletClaims.AdminPolicy, policy => policy
                .RequireAuthenticatedUser()
                .RequireRole(WalletClaims.AdminRole));

            // Locked by default: a new endpoint needs a key unless it opts out with [AllowAnonymous].
            options.FallbackPolicy = new AuthorizationPolicyBuilder(WalletClaims.Scheme)
                .RequireAuthenticatedUser()
                .Build();
        });

        return services;
    }
}
