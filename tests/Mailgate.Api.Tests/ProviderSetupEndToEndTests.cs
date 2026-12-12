using System.Net.Http.Json;
using Mailgate.Api.Tests.Data;
using Mailgate.Core.Providers;
using Mailgate.Core.Queue;
using Mailgate.Core.Rotation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mailgate.Api.Tests;

/// <summary>PRV-002 and PRV-003 with a real database: mail posted before any provider exists waits, then goes once one is added.</summary>
[Collection(SqlServerCollection.Name)]
public class ProviderSetupEndToEndTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Mail_posted_before_any_provider_exists_waits_and_is_sent_after_one_is_added_without_a_restart()
    {
        var clock = new FakeTime(DateTimeOffset.UtcNow);
        var factory = new MailgateFactory { UseInMemoryStores = false, WorkerEnabled = true, SeedProviders = false, Clock = clock };
        factory.ExtraSettings["ConnectionStrings:Default"] = await sql.CreateDatabaseConnectionStringAsync();
        using var _ = factory;
        using var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails")
        {
            Content = JsonContent.Create(new { to = "user@example.test", subject = "Hello", textBody = "Hi" }),
        };
        request.Headers.Add("X-Api-Key", MailgateFactory.KeyA);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, (await client.SendAsync(request)).StatusCode);

        var waiting = await WaitForAsync(factory, m => m.LastError == MessageDispatcher.NoProviderNote);
        Assert.Equal(MessageStatus.Queued, waiting.Status);
        Assert.Equal(0, waiting.Attempts);
        Assert.Empty(factory.Provider.Received);

        // The owner adds a provider (as the Providers page does: store, then reload the roster).
        var store = factory.Services.GetRequiredService<IProviderStore>();
        await store.SetSenderAddressAsync(MailgateFactory.SenderAddress);
        await store.AddAsync(new ProviderSettings("test", new QuotaPolicy(10, QuotaWindow.Daily), new Dictionary<string, string> { ["ApiKey"] = "k", ["Region"] = "US" }, null));
        await factory.Services.GetRequiredService<ProviderRoster>().RefreshAsync();
        clock.Set(clock.GetUtcNow().AddMinutes(1).AddSeconds(1));

        var sent = await WaitForAsync(factory, m => m.Status == MessageStatus.Sent);
        Assert.Equal("test", sent.Provider);
        Assert.Equal(MailgateFactory.SenderAddress, Assert.IsType<FakeProviderAdapter>(
            factory.Services.GetServices<IProviderAdapter>().Single(a => a.Name == "test")).Built.Last().SenderAddress);
        Assert.Single(factory.Provider.Received);
    }

    private static async Task<QueuedMessage> WaitForAsync(MailgateFactory factory, Func<QueuedMessage, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        QueuedMessage? message = null;
        while (DateTime.UtcNow < deadline)
        {
            await using var ctx = factory.Services.GetRequiredService<IDbContextFactory<Mailgate.Infrastructure.Data.MailgateDbContext>>().CreateDbContext();
            message = await ctx.Messages.AsNoTracking().SingleOrDefaultAsync();
            if (message is not null && condition(message))
            {
                return message;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"The message never reached the expected state (last: {message?.Status}, {message?.LastError}).");
    }
}
