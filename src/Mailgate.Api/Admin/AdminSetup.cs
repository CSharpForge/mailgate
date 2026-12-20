using Mailgate.Core.Admin;
using Mailgate.Core.Sites;
using Mailgate.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Mailgate.Api;

/// <summary>Everything the admin interface needs. Registered unless Mailgate:Admin:Enabled is false (docs/specs/admin.md).</summary>
public static class AdminSetup
{
    public const string PathBase = "/admin";
    public const string SignInPath = "/admin/signin";

    /// <summary>
    /// The policy for admin responses: no script at all, styles, images and form posts only from this site. Everything else uses the
    /// stricter default (nothing allowed).
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'self'; img-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    public static IServiceCollection AddMailgateAdmin(this IServiceCollection services, IConfiguration configuration)
    {
        var admin = configuration.GetSection("Mailgate:Admin").Get<AdminOptions>() ?? new AdminOptions();
        admin.Validate();

        services.AddSingleton<SetupCodeVault>();
        services.AddSingleton<OwnerSetupGate>();
        services.AddSingleton(sp => new AttemptLimiter(
            admin.MaxFailuresPerAddress, TimeSpan.FromMinutes(admin.FailureWindowMinutes), sp.GetRequiredService<TimeProvider>()));

        // The keys behind cookies and form tokens are kept in the database, each encrypted with the secrets key, so a restart does not sign
        // the owner out (ADM-074). This is Microsoft's EF Core key store; the encryption uses the documented IXmlEncryptor extension point.
        services.AddDataProtection()
            .SetApplicationName("mailgate")
            .PersistKeysToDbContext<MailgateDbContext>();
        services.AddOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>()
            .Configure<Mailgate.Infrastructure.Secrets.SecretBox>((options, secrets) => options.XmlEncryptor = new Mailgate.Infrastructure.Secrets.SecretBoxXmlEncryptor(secrets));

        // Identity's stores want a context of their own per request; the application otherwise builds contexts from the factory.
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<MailgateDbContext>>().CreateDbContext());

        services.AddAuthentication(options =>
            {
                options.DefaultScheme = IdentityConstants.ApplicationScheme;
                options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
            })
            .AddIdentityCookies();

        services.AddIdentityCore<IdentityUser>(options =>
            {
                // Length is what counts: a long password with no composition rules.
                options.Password.RequiredLength = OwnerService.MinimumPasswordLength;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequiredUniqueChars = 1;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = admin.MaxFailedSignIns;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(admin.LockoutMinutes);
            })
            .AddEntityFrameworkStores<MailgateDbContext>()
            .AddSignInManager();

        // One owner, so a slow hash costs nothing: more iterations than Identity's default.
        services.Configure<PasswordHasherOptions>(options => options.IterationCount = 600_000);

        // Check the account on every request, so signing out (a new security stamp) ends every copy of the cookie at once.
        services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.Zero);

        services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
            .Configure<TimeProvider>((options, time) => options.TimeProvider = time);
        services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.Name = "mailgate.admin";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // HTTPS is required (AdminHttpsMiddleware), so Secure, except from this machine
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = PathBase;
            options.Cookie.IsEssential = true;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(admin.SessionIdleMinutes);
            options.SlidingExpiration = true;
            options.LoginPath = SignInPath;
            options.AccessDeniedPath = SignInPath;

            // Pages go to the sign-in page (without a return address to follow); actions are simply refused.
            options.Events.OnRedirectToLogin = context => RefuseOrRedirect(context.Response, context.Request);
            options.Events.OnRedirectToAccessDenied = context => RefuseOrRedirect(context.Response, context.Request);
        });

        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = "mailgate.antiforgery";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = PathBase;
            options.SuppressXFrameOptionsHeader = true; // the security headers already say DENY
        });

        services.AddRazorPages(options =>
        {
            options.Conventions.AuthorizeFolder("/Admin");
            options.Conventions.AllowAnonymousToPage("/Admin/Index");
            options.Conventions.AllowAnonymousToPage("/Admin/SignIn");
            options.Conventions.AllowAnonymousToPage("/Admin/Setup");
        });

        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(admin));
        services.AddScoped<OwnerService>();
        services.AddSingleton<SiteAdmin>();
        services.AddSingleton<SuppressionAdmin>();
        services.AddSingleton<Mailgate.Core.Providers.ProviderAdmin>();
        services.AddHostedService<AdminStartup>();
        return services;
    }

    public static void MapMailgateAdmin(this IEndpointRouteBuilder app)
    {
        // The bare address opens the admin interface instead of an empty 404 (ADM-073). The network check still runs first.
        app.MapGet("/", () => Results.Redirect(PathBase)).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/admin/admin.css", () => Results.Text(AdminStyles.Css, "text/css")).AllowAnonymous();
        app.MapGet("/admin/favicon.svg", () => Results.Text(AdminStyles.Mark, "image/svg+xml")).AllowAnonymous(); // ADM-079
        app.MapRazorPages();
    }

    private static Task RefuseOrRedirect(HttpResponse response, HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        {
            response.Redirect(SignInPath);
        }
        else
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// At start, with no owner yet, makes the one-time code that guards the setup page and writes it to the log. This is the one place a secret
/// is logged on purpose (docs/specs/admin.md, Decisions): it is random, kept in memory only, new at every start, and dead once setup is done.
/// </summary>
public sealed class AdminStartup(IServiceProvider services, SetupCodeVault vault, ILogger<AdminStartup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var owner = scope.ServiceProvider.GetRequiredService<OwnerService>();
        if (await owner.HasOwnerAsync(cancellationToken))
        {
            logger.LogInformation("The admin interface is on. An owner account exists.");
            return;
        }

        var code = vault.Issue();
        logger.LogWarning(
            "The admin interface has no owner yet. Open /admin/setup and enter this one-time setup code (it changes at every start and stops working once setup is done): {SetupCode}",
            code);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The admin interface carries a password. It is served over HTTPS (behind the trusted proxy, the scheme the proxy forwards), and over plain
/// HTTP only to a caller on this machine or, unless Mailgate:Admin:AllowPlainHttpOnPrivateNetworks is false, on a private network (ADM-072):
/// the owner's own LAN, where mailgate runs without a TLS proxy. Everything else gets an empty 403 and a log line saying why.
/// </summary>
public sealed class AdminHttpsMiddleware(RequestDelegate next, IConfiguration configuration, ILogger<AdminHttpsMiddleware> logger)
{
    private readonly bool _privateNetworks = configuration.GetValue("Mailgate:Admin:AllowPlainHttpOnPrivateNetworks", true);

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments(AdminSetup.PathBase) && !context.Request.IsHttps && !MayUsePlainHttp(context))
        {
            logger.LogWarning(
                "Access refused: the admin interface is served over plain HTTP only to private networks (caller {Address}). Reach it over HTTPS.",
                Caller.Address(context));
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.CompleteAsync();
            return;
        }

        await next(context);
    }

    /// <summary>No network address means a local socket; otherwise loopback (also IPv4-mapped IPv6), or a private network when allowed.</summary>
    private bool MayUsePlainHttp(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return true;
        }

        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return System.Net.IPAddress.IsLoopback(plain)
            || (_privateNetworks && Mailgate.Core.Access.NetworkAllowList.PrivateAndLoopback.Contains(plain));
    }
}

/// <summary>
/// The one style sheet of the admin pages (Admin/admin.css) and their mark (Admin/favicon.svg), embedded in the assembly and served by
/// mailgate itself so the pages never load anything from another host.
/// </summary>
public static class AdminStyles
{
    private static readonly Lazy<string> Sheet = new(() => Read("Mailgate.Api.admin.css", "The admin style sheet"));

    private static readonly Lazy<string> MarkSvg = new(() => Read("Mailgate.Api.favicon.svg", "The admin mark"));

    public static string Css => Sheet.Value;

    /// <summary>The mark (Admin/favicon.svg): the favicon and the brand's picture (ADM-079).</summary>
    public static string Mark => MarkSvg.Value;

    private static string Read(string resource, string what)
    {
        using var stream = typeof(AdminStyles).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException(what + " is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
