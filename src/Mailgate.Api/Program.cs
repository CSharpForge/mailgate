using Mailgate.Api;

var builder = WebApplication.CreateBuilder(args);

// Defence in depth: the validator caps bodies at 256 KB; this stops oversized requests before they are read.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 1024 * 1024);

builder.Services.AddMailgate(builder.Configuration);
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.GlobalLimiter = Endpoints.CreateRateLimiter();
});

var app = builder.Build();

app.UseMiddleware<SiteResolutionMiddleware>();
app.UseRateLimiter();
app.MapEmailEndpoints();

app.Run();

public partial class Program;
