using Mailgate.Infrastructure.Dns;
using Mailgate.Infrastructure.Secrets;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Tests.Dns;

/// <summary>DOM-013: the Cloudflare token in SQL Server, encrypted.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlDnsSettingsTests(SqlServerFixture fixture)
{
    private const string Key = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string OtherKey = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";
    private const string Token = "not-a-real-cloudflare-token-0123";

    [Fact]
    public async Task The_token_is_stored_encrypted_read_back_replaced_and_removed()
    {
        var db = await fixture.CreateDatabaseAsync();
        var settings = new SqlDnsSettings(db, new SecretBox(Key));

        Assert.Null(await settings.GetTokenAsync());
        await settings.SetTokenAsync(Token);

        Assert.Equal(Token, await new SqlDnsSettings(db, new SecretBox(Key)).GetTokenAsync());
        await using (var ctx = db.CreateDbContext())
        {
            var stored = await ctx.Settings.SingleAsync(s => s.Name == SqlDnsSettings.TokenSetting);
            Assert.DoesNotContain(Token, stored.Value);
        }

        await settings.SetTokenAsync(Token + "-2");
        Assert.Equal(Token + "-2", await settings.GetTokenAsync());

        await settings.SetTokenAsync(null);
        Assert.Null(await settings.GetTokenAsync());
        await settings.SetTokenAsync(null);
    }

    [Fact]
    public async Task A_token_stored_under_another_key_reads_as_none()
    {
        var db = await fixture.CreateDatabaseAsync();
        await new SqlDnsSettings(db, new SecretBox(Key)).SetTokenAsync(Token);

        Assert.Null(await new SqlDnsSettings(db, new SecretBox(OtherKey)).GetTokenAsync());
    }
}
