using Mailgate.Api;

var builder = WebApplication.CreateBuilder(args);

// Defence in depth: the validator caps bodies at 256 KB; this stops oversized requests before they are read.
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Limits.MaxRequestBodySize = 1024 * 1024;
    kestrel.AddServerHeader = false; // do not announce the server software
});

builder.Services.AddMailgate(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi(OpenApiDocumentation.DocumentName, options => OpenApiDocumentation.Configure(options));
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.GlobalLimiter = Endpoints.CreateRateLimiter();
});

var app = builder.Build();

// Order matters: note who the proxy is, believe its forwarding headers, add security headers, then close the door to outsiders.
app.UseMiddleware<ProxyMarkMiddleware>();
if (app.Services.GetRequiredService<AccessPolicy>().TrustedProxies.Networks.Count > 0)
{
    app.UseForwardedHeaders();
}

app.UseMiddleware<SecurityHeadersMiddleware>();

// Unhandled errors become a plain 500 (providers retry webhooks on it); details are never sent to the caller.
app.UseExceptionHandler();
app.UseMiddleware<AccessControlMiddleware>();
app.UseMiddleware<SiteResolutionMiddleware>();
app.UseRateLimiter();
if (app.Configuration.GetValue<bool>("Mailgate:OpenApi:Enabled"))
{
    app.MapOpenApi(); // /openapi/v1.json; off unless enabled, and then only for allowed networks
}

app.MapEmailEndpoints();
app.MapWebhookEndpoints();

app.Run();

public partial class Program;
