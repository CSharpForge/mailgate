using Mailgate.Infrastructure.Secrets;

namespace Mailgate.Infrastructure.Tests.Secrets;

/// <summary>PRV-012 and PRV-013: provider secrets are encrypted with AES-256-GCM under Mailgate:Secrets:Key.</summary>
public class SecretBoxTests
{
    private const string Key = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string OtherKey = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    [Fact]
    public void A_value_comes_back_unchanged_in_its_own_context()
    {
        var box = new SecretBox(Key);

        var stored = box.Protect("xkeysib-not-a-real-key ✓", "provider:brevo:values");

        Assert.True(box.TryUnprotect(stored, "provider:brevo:values", out var plain));
        Assert.Equal("xkeysib-not-a-real-key ✓", plain);
    }

    [Fact]
    public void The_stored_form_does_not_contain_the_value_and_differs_every_time()
    {
        var box = new SecretBox(Key);

        var first = box.Protect("not-a-real-key-123", "c");
        var second = box.Protect("not-a-real-key-123", "c");

        Assert.StartsWith("v1.", first);
        Assert.DoesNotContain("not-a-real-key", first);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void A_value_does_not_open_in_another_context_with_another_key_or_when_altered()
    {
        var box = new SecretBox(Key);
        var stored = box.Protect("secret", "provider:brevo:values");
        var bytes = Convert.FromBase64String(stored[3..]);
        bytes[^1] ^= 1;
        var altered = "v1." + Convert.ToBase64String(bytes);

        Assert.False(box.TryUnprotect(stored, "provider:mailjet:values", out _));
        Assert.False(new SecretBox(OtherKey).TryUnprotect(stored, "provider:brevo:values", out _));
        Assert.False(box.TryUnprotect(altered, "provider:brevo:values", out _));
        Assert.False(box.TryUnprotect("v1.not base64!", "provider:brevo:values", out _));
        Assert.False(box.TryUnprotect("plain text", "provider:brevo:values", out _));
        Assert.False(box.TryUnprotect("v1.AAAA", "provider:brevo:values", out _));
        Assert.False(box.TryUnprotect(null, "provider:brevo:values", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00112233445566778899aabbccddeeff")]
    [InlineData("00112233445566778899aabbccddeeff00112233445566778899aabbccddeef")]
    [InlineData("zz112233445566778899aabbccddeeff00112233445566778899aabbccddeeff")]
    public void A_missing_or_malformed_key_is_refused_naming_the_setting(string? key)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new SecretBox(key));

        Assert.Contains("Mailgate:Secrets:Key", error.Message);
    }

    [Fact]
    public void Upper_case_and_surrounding_spaces_are_accepted()
    {
        var box = new SecretBox("  " + Key.ToUpperInvariant() + " ");

        Assert.True(new SecretBox(Key).TryUnprotect(box.Protect("x", "c"), "c", out var plain));
        Assert.Equal("x", plain);
    }
}
