using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.RegularExpressions;
using Mailgate.Api.Tests.Data;
using Mailgate.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api.Tests.Admin;

/// <summary>
/// The real application with the admin interface on and a real SQL Server database, plus a browser-like client: cookies are kept,
/// redirects are not followed, the address is https (the admin cookies are Secure), and forms are posted with their antiforgery token.
/// </summary>
internal sealed partial class AdminHarness : IDisposable
{
    public const string Password = "correct horse battery staple";

    private readonly List<HttpClient> _clients = [];

    private AdminHarness(MailgateFactory factory, string connectionString)
    {
        Factory = factory;
        ConnectionString = connectionString;
    }

    public MailgateFactory Factory { get; }

    public string ConnectionString { get; }

    /// <summary>The most recent setup code written to the log, or null when none was.</summary>
    public string? SetupCode => SetupCodeRegex().Matches(string.Join('\n', Factory.Logs.Lines)).LastOrDefault()?.Value;

    public static async Task<AdminHarness> StartAsync(
        SqlServerFixture sql,
        string? connectionString = null,
        bool adminEnabled = true,
        TimeProvider? clock = null,
        Dictionary<string, string>? settings = null,
        string[]? extraProviders = null,
        bool seedProviders = true,
        string[]? domainProviders = null)
    {
        connectionString ??= await sql.CreateDatabaseConnectionStringAsync();
        var factory = new MailgateFactory { WorkerEnabled = false, UseInMemoryStores = false, AdminEnabled = adminEnabled, Clock = clock, ExtraProviders = extraProviders ?? [], SeedProviders = seedProviders, DomainProviders = domainProviders ?? [] };
        factory.ExtraSettings["ConnectionStrings:Default"] = connectionString;
        foreach (var (key, value) in settings ?? [])
        {
            factory.ExtraSettings[key] = value;
        }

        var harness = new AdminHarness(factory, connectionString);
        _ = factory.Server; // starts the application: migrations, seeding, the setup code
        return harness;
    }

    /// <summary>A new browser: its own cookies, optionally pretending to call from another address.</summary>
    public HttpClient NewBrowser(string? address = null, bool https = true)
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(https ? "https://localhost" : "http://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        if (address is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-Remote-IP", address);
        }

        _clients.Add(client);
        return client;
    }

    public async Task<(HttpResponseMessage Response, string Html)> GetAsync(HttpClient browser, string path)
    {
        var response = await browser.GetAsync(path);
        return (response, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Posts a form the way a browser would, with the antiforgery token found in <paramref name="pageWithToken"/>.</summary>
    public async Task<(HttpResponseMessage Response, string Html)> PostAsync(
        HttpClient browser, string path, IDictionary<string, string> fields, string pageWithToken, bool withToken = true)
    {
        var form = new Dictionary<string, string>(fields);
        if (withToken)
        {
            form["__RequestVerificationToken"] = TokenFrom(pageWithToken);
        }

        var response = await browser.PostAsync(path, new FormUrlEncodedContent(form));
        return (response, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Gets the page that holds the form, then posts it.</summary>
    public async Task<(HttpResponseMessage Response, string Html)> SubmitAsync(
        HttpClient browser, string pagePath, string postPath, IDictionary<string, string> fields)
    {
        var (_, html) = await GetAsync(browser, pagePath);
        return await PostAsync(browser, postPath, fields, html);
    }

    /// <summary>Runs the first-run setup (one step) and returns what the owner would keep: the name and the password.</summary>
    public async Task<OwnerCredentials> CompleteSetupAsync(string userName = "owner", string password = Password)
    {
        var browser = NewBrowser();
        var result = await SubmitAsync(browser, "/admin/setup", "/admin/setup", new Dictionary<string, string>
        {
            ["SetupCode"] = SetupCode ?? throw new InvalidOperationException("No setup code was logged."),
            ["UserName"] = userName,
            ["Password"] = password,
            ["ConfirmPassword"] = password,
        });
        Assert.Equal(HttpStatusCode.OK, result.Response.StatusCode);
        return new OwnerCredentials(userName, password);
    }

    /// <summary>Signs the owner in and returns the browser that now holds the session.</summary>
    public async Task<HttpClient> SignInAsync(OwnerCredentials owner, string? address = null)
    {
        var browser = NewBrowser(address);
        var result = await SubmitAsync(browser, "/admin/signin", "/admin/signin", new Dictionary<string, string>
        {
            ["UserName"] = owner.UserName,
            ["Password"] = owner.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, result.Response.StatusCode);
        return browser;
    }

    public MailgateDbContext OpenDatabase() =>
        new(new DbContextOptionsBuilder<MailgateDbContext>().UseSqlServer(ConnectionString).Options);

    /// <summary>The app's own context factory, for writing through the SQL stores.</summary>
    public IDbContextFactory<MailgateDbContext> OpenDatabaseFactory() =>
        Factory.Services.GetRequiredService<IDbContextFactory<MailgateDbContext>>();

    public static string TokenFrom(string html) =>
        TokenRegex().Match(html) is { Success: true } m ? m.Groups[1].Value : throw new InvalidOperationException("No antiforgery token in the page.");

    public void Dispose()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }

        Factory.Dispose();
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenRegex();

    [GeneratedRegex("[A-Z2-7]{4}(?:-[A-Z2-7]{4}){7}")]
    private static partial Regex SetupCodeRegex();
}

internal sealed record OwnerCredentials(string UserName, string Password);
