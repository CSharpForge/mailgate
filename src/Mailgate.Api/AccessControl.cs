using Mailgate.Core.Access;
using Microsoft.AspNetCore.HttpOverrides;

namespace Mailgate.Api;

/// <summary>Who may call the API and which reverse proxy to believe, read from configuration. See docs/specs/access.md.</summary>
public sealed class AccessPolicy(NetworkAllowList allowed, NetworkAllowList trustedProxies)
{
    public NetworkAllowList Allowed { get; } = allowed;

    public NetworkAllowList TrustedProxies { get; } = trustedProxies;

    public static AccessPolicy FromConfiguration(IConfiguration configuration)
    {
        const string allowedSetting = "Mailgate:Access:AllowedNetworks";
        const string proxiesSetting = "Mailgate:Access:TrustedProxies";

        var allowed = ReadList(configuration, allowedSetting);
        var proxies = ReadList(configuration, proxiesSetting);

        return new AccessPolicy(
            allowed.Length == 0 ? NetworkAllowList.PrivateAndLoopback : NetworkAllowList.Parse(allowed, allowedSetting),
            NetworkAllowList.Parse(proxies, proxiesSetting));
    }

    /// <summary>
    /// A list setting may be given as indexed entries (Setting:0, Setting:1) or as one value separated by commas, semicolons or spaces,
    /// which is what an environment variable usually is. An empty value means "not set".
    /// </summary>
    private static string[] ReadList(IConfiguration configuration, string setting)
    {
        var section = configuration.GetSection(setting);
        var single = (section.Value ?? string.Empty).Split([',', ';', ' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return [.. single, .. section.GetChildren().Select(child => child.Value ?? string.Empty)];
    }
}

/// <summary>Notes, before forwarding headers are applied, whether the connection came from the trusted reverse proxy.</summary>
public sealed class ProxyMarkMiddleware(RequestDelegate next, AccessPolicy policy)
{
    public const string ItemKey = "mailgate.from-trusted-proxy";

    public Task InvokeAsync(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        context.Items[ItemKey] = remote is not null && policy.TrustedProxies.Contains(remote);
        return next(context);
    }
}

/// <summary>
/// Closes everything except the webhook door to callers outside the owner's networks, and refuses forwarding headers that nobody
/// trusted (so a reverse proxy in front cannot make outsiders look local, and nobody can fake a local address).
/// </summary>
public sealed class AccessControlMiddleware(RequestDelegate next, AccessPolicy policy, ILogger<AccessControlMiddleware> logger)
{
    private static readonly string[] ForwardingHeaders =
        ["X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Forwarded-Scheme", "X-Forwarded-Port", "Forwarded", "X-Real-IP"];

    public async Task InvokeAsync(HttpContext context)
    {
        // The one public door: providers call it from the internet, and each call proves itself with a secret or signature.
        if (context.Request.Path.StartsWithSegments("/webhooks"))
        {
            await next(context);
            return;
        }

        var fromTrustedProxy = context.Items[ProxyMarkMiddleware.ItemKey] is true;
        var address = context.Connection.RemoteIpAddress;

        if (fromTrustedProxy)
        {
            // The proxy's own entry was already taken; anything still in X-Forwarded-For is a longer chain someone could have faked.
            if (context.Request.Headers.ContainsKey("X-Forwarded-For"))
            {
                await RefuseAsync(context, "a forwarding chain longer than the trusted proxy's own entry", address);
                return;
            }
        }
        else if (ForwardingHeaders.Any(context.Request.Headers.ContainsKey))
        {
            await RefuseAsync(context, "a forwarding header from a sender that is not a trusted proxy", address);
            return;
        }

        // No network address means a local socket, which is the owner's machine.
        if (address is not null && !policy.Allowed.Contains(address))
        {
            await RefuseAsync(context, "the caller is not in the allowed networks", address);
            return;
        }

        await next(context);
    }

    private async Task RefuseAsync(HttpContext context, string reason, System.Net.IPAddress? address)
    {
        // Only the reason and the address are logged: never headers, keys or bodies.
        logger.LogWarning("Access refused: {Reason} (caller {Address})", reason, address?.ToString() ?? "local");
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.CompleteAsync();
    }
}

/// <summary>Headers that make browsers treat the responses as inert data, and keep them out of caches.</summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next, IConfiguration configuration)
{
    private const string DefaultPolicy = "default-src 'none'; frame-ancestors 'none'";
    private readonly bool _adminEnabled = configuration.GetValue<bool>("Mailgate:Admin:Enabled");

    public Task InvokeAsync(HttpContext context)
    {
        // The admin pages need their style sheet and their forms; nothing else is ever allowed, and no script at all.
        var policy = _adminEnabled && context.Request.Path.StartsWithSegments(AdminSetup.PathBase) ? AdminSetup.ContentSecurityPolicy : DefaultPolicy;
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Cache-Control"] = "no-store";
            headers["Referrer-Policy"] = "no-referrer";
            headers["X-Frame-Options"] = "DENY";
            headers["Content-Security-Policy"] = policy;
            return Task.CompletedTask;
        });
        return next(context);
    }
}

internal static class AccessControlSetup
{
    /// <summary>Believe forwarding headers only from the trusted proxies, and take exactly one entry from them.</summary>
    public static void ConfigureForwardedHeaders(IServiceCollection services, AccessPolicy policy)
    {
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            options.ForwardLimit = 1;
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            foreach (var network in policy.TrustedProxies.Networks)
            {
                options.KnownIPNetworks.Add(network);
            }
        });
    }
}
