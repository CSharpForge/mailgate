using Mailgate.Api;

var builder = WebApplication.CreateBuilder(args);

// Defence in depth: the validator caps bodies at 256 KB; this stops oversized requests before they are read.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 1024 * 1024);

builder.Services.AddMailgate(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi(OpenApiDocumentation.DocumentName, options => OpenApiDocumentation.Configure(options));
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.GlobalLimiter = Endpoints.CreateRateLimiter();
});

var app = builder.Build();

// Unhandled errors become a plain 500 (providers retry webhooks on it); details are never sent to the caller.
app.UseExceptionHandler();
app.UseMiddleware<SiteResolutionMiddleware>();
app.UseRateLimiter();
app.MapOpenApi(); // /openapi/v1.json, public: it describes the API and holds no secrets
app.MapEmailEndpoints();
app.MapWebhookEndpoints();

app.Run();

public partial class Program;
