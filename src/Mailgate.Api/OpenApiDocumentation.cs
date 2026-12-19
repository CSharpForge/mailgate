using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Mailgate.Api;

/// <summary>The title, description and API-key scheme of the published OpenAPI description (see docs/specs/openapi.md).</summary>
internal static class OpenApiDocumentation
{
    public const string DocumentName = "v1";
    public const string SecuritySchemeName = "ApiKey";

    public static OpenApiOptions Configure(OpenApiOptions options)
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "mailgate",
                Version = "1.0",
                Description =
                    "A self-hosted email gateway. Sites hand it a message; it queues it, sends it through free provider tiers, " +
                    "tracks delivery and keeps a suppression list. Every request carries the site's key in the X-Api-Key header.",
            };

            // Each deployment has its own address; tools ask for it. (Left to itself ASP.NET Core would list the request's host.)
            document.Servers = null;

            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                [SecuritySchemeName] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey,
                    In = ParameterLocation.Header,
                    Name = SiteResolutionMiddleware.HeaderName,
                    Description = "The site's API key, given to the site by the mailgate owner.",
                },
            };
            return Task.CompletedTask;
        });

        // to, cc and bcc take one address or an array of them (send-api.md API-017); describe both forms.
        options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonTypeInfo.Type == typeof(Mailgate.Core.Submission.AddressList))
            {
                schema.Type = null;
                schema.Items = null;
                schema.Description = "One email address, or an array of them.";
                schema.OneOf =
                [
                    new OpenApiSchema { Type = JsonSchemaType.String, Format = "email" },
                    new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String, Format = "email" } },
                ];
            }

            return Task.CompletedTask;
        });

        // Every operation needs the key.
        options.AddOperationTransformer((operation, context, _) =>
        {
            operation.Security =
            [
                new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(SecuritySchemeName, context.Document)] = [] },
            ];
            return Task.CompletedTask;
        });

        return options;
    }
}
