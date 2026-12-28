using Wallet.Core.Security;

namespace Wallet.UnitTests;

public sealed class ApiKeyFormatTests
{
    private static readonly Guid KeyId = Guid.Parse("0123456789abcdef0123456789abcdef");

    private static byte[] Secret() => Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 3)).ToArray();

    private static string ValidKey() => ApiKeyFormat.Format(KeyId, Secret());

    public static TheoryData<string?> BadInputs()
    {
        var valid = ValidKey();
        var rest = valid[ApiKeyFormat.Prefix.Length..];
        var withZ = valid.ToCharArray();
        withZ[10] = 'z';

        return new TheoryData<string?>
        {
            null,
            "",
            "   ",
            "wsk_",
            "WSK_" + rest,
            new string(withZ),
            valid[..^1],
            valid + "_x",
            " " + valid,
            new string('a', 10_000),
        };
    }

    [Fact]
    public void Format_then_TryParse_round_trips()
    {
        var secret = Secret();
        var raw = ApiKeyFormat.Format(KeyId, secret);

        Assert.StartsWith("wsk_", raw);
        Assert.Equal(4 + 32 + 1 + 64, raw.Length);
        Assert.Equal(raw.ToLowerInvariant(), raw);

        Assert.True(ApiKeyFormat.TryParse(raw, out var parsed));
        Assert.Equal(KeyId, parsed.KeyId);
        Assert.Equal(secret, parsed.Secret);
    }

    [Theory]
    [MemberData(nameof(BadInputs))]
    public void TryParse_rejects_bad_input(string? raw)
    {
        Assert.False(ApiKeyFormat.TryParse(raw, out _));
    }

    [Fact]
    public void TryParse_accepts_uppercase_hex_after_the_prefix()
    {
        var rest = ValidKey()[ApiKeyFormat.Prefix.Length..];

        Assert.True(ApiKeyFormat.TryParse("wsk_" + rest.ToUpperInvariant(), out var parsed));
        Assert.Equal(KeyId, parsed.KeyId);
        Assert.Equal(Secret(), parsed.Secret);
    }

    [Fact]
    public void Hash_is_sha256_of_the_raw_bytes()
    {
        var expected = Convert.FromHexString("66687AADF862BD776C8FC18B8E9F8E20089714856EE233B3902A591D0D5F2925");

        Assert.Equal(expected, ApiKeyFormat.Hash(new byte[32]));
    }

    [Fact]
    public void Matches_is_true_only_for_the_right_secret()
    {
        var secret = Secret();
        var hash = ApiKeyFormat.Hash(secret);
        var flipped = (byte[])secret.Clone();
        flipped[0] ^= 0xFF;

        Assert.True(ApiKeyFormat.Matches(secret, hash));
        Assert.False(ApiKeyFormat.Matches(flipped, hash));
        Assert.False(ApiKeyFormat.Matches(secret, hash[..31]));
    }

    [Fact]
    public void NewSecret_returns_32_distinct_random_bytes()
    {
        var a = ApiKeyFormat.NewSecret();
        var b = ApiKeyFormat.NewSecret();

        Assert.Equal(32, a.Length);
        Assert.NotEqual(a, b);
    }
}
