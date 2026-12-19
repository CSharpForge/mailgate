using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Microsoft.AspNetCore.Http.Features;

namespace Mailgate.Api;

/// <summary>
/// Raises the request body limit to <see cref="MessageLimits.MaxRequestBytes"/> for <c>POST /v1/emails</c> from a site with a valid key, the
/// only request that carries attachments (send-api.md API-019). Every other request keeps Kestrel's 1 MB limit. This is the per-request
/// override Microsoft documents for Kestrel (<see cref="IHttpMaxRequestBodySizeFeature"/>).
/// </summary>
public sealed class LargeSendBodyMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (HttpMethods.IsPost(context.Request.Method)
            && context.Request.Path.Equals("/v1/emails", StringComparison.OrdinalIgnoreCase)
            && context.Items[SiteResolutionMiddleware.ItemKey] is Site
            && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MessageLimits.MaxRequestBytes;
        }

        return next(context);
    }
}
