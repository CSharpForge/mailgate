using Mailgate.Infrastructure.Data;
using Mailgate.Infrastructure.Secrets;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mailgate.Infrastructure.Tests.Secrets;

/// <summary>ADM-074: the sign-in keys are stored in SQL Server, encrypted with the secrets key, and survive a restart.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlSignInKeyStoreTests(SqlServerFixture fixture)
{
    private const string Key = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string OtherKey = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    /// <summary>Data Protection as mailgate sets it up, over <paramref name="db"/>: one "start" of the application.</summary>
    private static ServiceProvider Start(TestDatabase db, string secretsKey)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new SecretBox(secretsKey));
        services.AddScoped(_ => db.CreateDbContext());
        services.AddDataProtection().SetApplicationName("mailgate").PersistKeysToDbContext<MailgateDbContext>();
        services.AddOptions<KeyManagementOptions>().Configure<SecretBox>((o, box) => o.XmlEncryptor = new SecretBoxXmlEncryptor(box));
        return services.BuildServiceProvider();
    }

    private static IDataProtector Protector(ServiceProvider app) => app.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");

    [Fact]
    public async Task A_token_made_before_a_restart_is_still_accepted_after_it()
    {
        var db = await fixture.CreateDatabaseAsync();
        string token;
        using (var first = Start(db, Key))
        {
            token = Protector(first).Protect("signed-in owner");
        }

        using var second = Start(db, Key);

        Assert.Equal("signed-in owner", Protector(second).Unprotect(token));
    }

    [Fact]
    public async Task The_stored_key_is_encrypted_and_holds_no_key_material_in_the_clear()
    {
        var db = await fixture.CreateDatabaseAsync();
        using (var app = Start(db, Key))
        {
            Protector(app).Protect("x");
        }

        await using var ctx = db.CreateDbContext();
        var stored = Assert.Single(await ctx.DataProtectionKeys.ToListAsync());
        Assert.Contains(SecretBoxXmlEncryptor.Element.LocalName, stored.Xml);
        Assert.DoesNotContain("masterKey", stored.Xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<value>", stored.Xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task After_the_secrets_key_changes_old_tokens_fail_and_new_ones_work()
    {
        var db = await fixture.CreateDatabaseAsync();
        string token;
        using (var first = Start(db, Key))
        {
            token = Protector(first).Protect("old session");
        }

        using var second = Start(db, OtherKey);

        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => Protector(second).Unprotect(token));
        var fresh = Protector(second).Protect("new session");
        Assert.Equal("new session", Protector(second).Unprotect(fresh));
    }
}
