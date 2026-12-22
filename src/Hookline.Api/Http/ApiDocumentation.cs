using Hookline.Api.Authentication;
using Microsoft.OpenApi;

namespace Hookline.Api.Http;

internal static class ApiDocumentation
{
    public static IServiceCollection AddApiDocumentation(this IServiceCollection services) =>
        services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "Hookline API",
                Version = "v1",
                Description = "Send an event once and Hookline delivers it to every endpoint that is subscribed to it.",
            };
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                [ApiKeyAuthentication.Scheme] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    Description = "A tenant key (hk_...), or the admin key for tenant routes.",
                },
            };
            document.Security =
            [
                new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference(ApiKeyAuthentication.Scheme, document)] = [],
                },
            ];
            return Task.CompletedTask;
        }));
}
