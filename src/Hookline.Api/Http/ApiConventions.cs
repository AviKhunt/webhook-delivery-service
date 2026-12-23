using System.Text.Json;
using System.Text.Json.Serialization;
using Hookline.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.WebUtilities;

namespace Hookline.Api.Http;

internal static class ApiConventions
{
    // The dashboard is WebAssembly and needs 'wasm-unsafe-eval'. Nothing may run inline or load from elsewhere.
    private const string DashboardPolicy =
        "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self'; img-src 'self' data:; "
        + "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    // The API reference ships its own inline bootstrap script and styles.
    private const string DocsPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
        + "font-src 'self' data:; object-src 'none'; base-uri 'self'; frame-ancestors 'none'";

    public static IServiceCollection AddApiConventions(this IServiceCollection services, IConfiguration configuration)
    {
        // Some hosts send the address of the client in a header of their own, such as X-Real-IP.
        services.Configure<ForwardedHeadersOptions>(options => options.ForwardedForHeaderName =
            configuration["ForwardedHeaders:ForwardedForHeaderName"] ?? ForwardedHeadersDefaults.XForwardedForHeaderName);

        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });

        // Always answer 400 to malformed input. By default, development throws an exception.
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
        return services;
    }

    /// <summary>Turns unhandled exceptions and bare status codes into the response envelope.</summary>
    public static void UseErrorEnvelopes(this WebApplication app)
    {
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            StatusCodeSelector = exception => exception is BadHttpRequestException badRequest
                ? badRequest.StatusCode
                : StatusCodes.Status500InternalServerError,
            ExceptionHandler = WriteStatusAsync,
        });
        app.UseStatusCodePages(context => WriteStatusAsync(context.HttpContext));
    }

    public static void UseSecurityHeaders(this WebApplication app) => app.Use((context, next) =>
    {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.ContentSecurityPolicy = context.Request.Path.StartsWithSegments("/docs") ? DocsPolicy : DashboardPolicy;
        if (context.Request.Path.StartsWithSegments("/v1"))
        {
            headers.CacheControl = "no-store";
        }

        return next(context);
    });

    private static Task WriteStatusAsync(HttpContext context)
    {
        var message = context.Response.StatusCode switch
        {
            StatusCodes.Status400BadRequest => "The request could not be read.",
            StatusCodes.Status401Unauthorized => "A valid API key is required.",
            StatusCodes.Status403Forbidden => "This API key may not do that.",
            StatusCodes.Status429TooManyRequests => "Too many requests. Try again later.",
            StatusCodes.Status500InternalServerError => "Something went wrong on our side.",
            var status => ReasonPhrases.GetReasonPhrase(status) + ".",
        };
        return context.Response.WriteAsJsonAsync(new ApiResponse<object>(false, Error: message));
    }
}
