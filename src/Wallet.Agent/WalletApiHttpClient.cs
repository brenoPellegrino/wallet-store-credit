namespace Wallet.Agent;

/// <summary>
/// Configures the named "WalletApi" HttpClient: base address plus the store API key sent on every request.
/// </summary>
internal static class WalletApiHttpClient
{
    private const string ApiKeyHeader = "X-Api-Key";

    public static void Configure(HttpClient client, Uri baseUrl, string apiKey)
    {
        client.BaseAddress = baseUrl;
        client.DefaultRequestHeaders.Add(ApiKeyHeader, apiKey);
    }
}
