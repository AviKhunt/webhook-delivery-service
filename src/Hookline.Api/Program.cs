using Hookline.Api.Authentication;
using Hookline.Api.Http;
using Hookline.Api.Operations;
using Hookline.Api.Routes;
using Hookline.Infrastructure;
using Hookline.Infrastructure.Demo;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;

if (args is ["healthcheck"])
{
    return await HealthProbe.RunAsync();
}

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddDemoKeys();
var settings = builder.Configuration.GetSection(HooklineOptions.SectionName).Get<HooklineOptions>() ?? new HooklineOptions();

builder.Services.AddHookline(builder.Configuration);
builder.Services.AddHooklineDemo(builder.Configuration);
builder.Services.AddHooklineTelemetry(
    builder.Configuration,
    "hookline-api",
    metrics => metrics.AddAspNetCoreInstrumentation(),
    tracing => tracing.AddAspNetCoreInstrumentation());
if (settings.RunDispatcherInApi)
{
    builder.Services.AddHooklineDispatcher();
}

builder.Services.AddApiKeyAuthentication();
builder.Services.AddApiRateLimiting(builder.Configuration);
builder.Services.AddApiConventions(builder.Configuration);
builder.Services.AddApiDocumentation();
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database", tags: [DatabaseHealthCheck.ReadyTag]);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = kestrel.ApplicationServices.GetRequiredService<IOptions<DemoOptions>>().Value.Enabled
        ? DemoRoutes.MaxRequestBytes
        : MessageRoutes.MaxRequestBytes;
});

var app = builder.Build();
var demo = app.Services.GetRequiredService<IOptions<DemoOptions>>().Value;

if (args is ["migrate"])
{
    await app.Services.MigrateDatabaseAsync();
    return 0;
}

if (settings.MigrateOnStartup)
{
    await app.Services.MigrateDatabaseAsync();
}

app.UseSecurityHeaders();
app.UseErrorEnvelopes();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapHealthEndpoints();
app.MapOpenApi();
app.MapScalarApiReference("/docs", options => options
    .WithTitle("Hookline API")
    .DisableDefaultFonts()
    .DisableTelemetry()
    .HideDeveloperTools() // Includes a pop-up advert for Scalar's own hosting.
    .HideClientButton()
    .DisableAgent()
    .DisableMcp());

var v1 = app.MapGroup("/v1").RequireRateLimiting(RateLimiting.PolicyName);
v1.MapTenantRoutes();
v1.MapEndpointRoutes();
v1.MapMessageRoutes();
v1.MapDeliveryRoutes();
v1.MapDemoRoutes(demo);
v1.MapFallback(() => Envelope.Fail(StatusCodes.Status404NotFound, "There is no such route.")).ExcludeFromDescription();

if (demo.Enabled)
{
    app.MapDemoReceivers();
}

app.MapStaticAssets();
app.MapFallbackToFile("index.html");

await app.RunAsync();
return 0;
