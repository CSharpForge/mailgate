using Mailgate.Core.Alerts;
using Mailgate.Infrastructure.Alerts;
using Mailgate.Infrastructure.Secrets;
using Mailgate.Infrastructure.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Tests.Alerts;

/// <summary>ALR-012: alert channels in SQL Server, each target encrypted.</summary>
[Collection(SqlServerCollection.Name)]
public class SqlAlertChannelStoreTests(SqlServerFixture fixture)
{
    private const string Key = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string OtherKey = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";
    private const string Url = "https://discord.com/api/webhooks/1/not-a-real-webhook-token";

    [Fact]
    public async Task Channels_are_stored_with_the_target_encrypted_and_come_back_after_a_restart()
    {
        var db = await fixture.CreateDatabaseAsync();
        var store = new SqlAlertChannelStore(db, new SecretBox(Key), TimeProvider.System);

        var id = await store.AddAsync(new AlertChannelSettings("discord", "Ops", Enabled: true, Url));

        Assert.NotNull(id);
        var channel = Assert.Single(await new SqlAlertChannelStore(db, new SecretBox(Key), TimeProvider.System).ListAsync());
        Assert.Equal((id.Value, "discord", "Ops", true, Url, true), (channel.Id, channel.Type, channel.Name, channel.Enabled, channel.Target, channel.Readable));
        await using var ctx = db.CreateDbContext();
        Assert.DoesNotContain("not-a-real-webhook-token", (await ctx.AlertChannels.SingleAsync()).Target);
    }

    [Fact]
    public async Task Names_are_unique_in_any_letter_case_and_updates_and_removal_work()
    {
        var db = await fixture.CreateDatabaseAsync();
        var store = new SqlAlertChannelStore(db, new SecretBox(Key), TimeProvider.System);
        var ops = (await store.AddAsync(new AlertChannelSettings("discord", "Ops", true, Url)))!.Value;
        var team = (await store.AddAsync(new AlertChannelSettings("discord", "Team", true, Url)))!.Value;

        Assert.Null(await store.AddAsync(new AlertChannelSettings("discord", "OPS", true, Url)));
        Assert.False(await store.UpdateAsync(team, new AlertChannelSettings("discord", "ops", true, Url)));
        Assert.True(await store.UpdateAsync(ops, new AlertChannelSettings("discord", "Ops 2", false, Url + "x")));
        await store.RemoveAsync(team);

        var channel = Assert.Single(await store.ListAsync());
        Assert.Equal(("Ops 2", false, Url + "x"), (channel.Name, channel.Enabled, channel.Target));
        Assert.False(await store.UpdateAsync(999, new AlertChannelSettings("discord", "X", true, Url)));
    }

    [Fact]
    public async Task A_target_stored_under_another_secrets_key_reads_as_unreadable()
    {
        var db = await fixture.CreateDatabaseAsync();
        await new SqlAlertChannelStore(db, new SecretBox(Key), TimeProvider.System).AddAsync(new AlertChannelSettings("discord", "Ops", true, Url));

        var channel = Assert.Single(await new SqlAlertChannelStore(db, new SecretBox(OtherKey), TimeProvider.System).ListAsync());

        Assert.False(channel.Readable);
        Assert.Null(channel.Target);
        Assert.Equal("Ops", channel.Name);
    }
}
