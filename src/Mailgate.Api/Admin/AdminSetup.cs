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

/// <summary>Everything the admin interface needs. Only registered when Mailgate:Admin:Enabled is true (docs/specs/admin.md).</summary>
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

        // The keys behind cookies and form tokens are kept in memory only (the container's disk is read-only), so a restart signs the owner out.
        services.AddDataProtection().UseEphemeralDataProtectionProvider();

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
            .AddSignInManager()
            .AddDefaultTokenProviders();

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

        services.AddScoped<OwnerService>();
        services.AddSingleton<SiteAdmin>();
        services.AddSingleton<SuppressionAdmin>();
        services.AddHostedService<AdminStartup>();
        return services;
    }

    public static void MapMailgateAdmin(this IEndpointRouteBuilder app)
    {
        app.MapGet("/admin/admin.css", () => Results.Text(AdminStyles.Css, "text/css")).AllowAnonymous();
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
/// The admin interface carries a password, so it is served only over HTTPS: the request must have reached the application as HTTPS
/// (behind the trusted proxy that means its forwarded scheme). The one exception is a caller on this machine, which keeps development
/// and the container's own checks working. Everything else gets an empty 403 and a log line saying why.
/// </summary>
public sealed class AdminHttpsMiddleware(RequestDelegate next, ILogger<AdminHttpsMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments(AdminSetup.PathBase) && !context.Request.IsHttps && !IsThisMachine(context))
        {
            logger.LogWarning(
                "Access refused: the admin interface is only served over HTTPS (caller {Address}). Reach it through the TLS proxy.",
                Caller.Address(context));
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.CompleteAsync();
            return;
        }

        await next(context);
    }

    /// <summary>No network address means a local socket; otherwise a loopback address (also when it arrives as IPv4-mapped IPv6).</summary>
    private static bool IsThisMachine(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        return address is null || System.Net.IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
    }
}

/// <summary>The one style sheet of the admin pages, served by mailgate itself so the pages never load anything from another host.</summary>
public static class AdminStyles
{
    public const string Css = """
        :root { color-scheme: light dark; }
        body { font: 16px/1.5 system-ui, sans-serif; margin: 0; background: Canvas; color: CanvasText; }
        header, main { max-width: 52rem; margin: 0 auto; padding: 1rem; }
        header { display: flex; flex-wrap: wrap; gap: 1rem; align-items: center; border-bottom: 1px solid GrayText; }
        header a { margin-right: .75rem; }
        header form { margin-left: auto; }
        h1 { font-size: 1.4rem; margin-top: 0; }
        label { display: block; margin: .75rem 0 .25rem; font-weight: 600; }
        input { font: inherit; padding: .4rem; width: 100%; max-width: 28rem; box-sizing: border-box; }
        button { font: inherit; padding: .4rem 1rem; margin-top: 1rem; cursor: pointer; }
        .error { border-left: 4px solid #c00; padding: .25rem .75rem; margin: 1rem 0; }
        .note { color: GrayText; }
        code { font: 1.1rem ui-monospace, monospace; word-break: break-all; }
        select { font: inherit; padding: .4rem; max-width: 28rem; }
        textarea { font: inherit; padding: .4rem; width: 100%; max-width: 28rem; box-sizing: border-box; }
        .notice { border-left: 4px solid #070; padding: .25rem .75rem; margin: 1rem 0; }
        .filters { margin-bottom: 1rem; }
        table { border-collapse: collapse; width: 100%; }
        th, td { text-align: left; padding: .3rem .5rem; border-bottom: 1px solid GrayText; }
        ul.codes { columns: 2; list-style: none; padding: 0; font: 1.1rem ui-monospace, monospace; }
        """;
}
