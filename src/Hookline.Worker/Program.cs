using Hookline.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHookline(builder.Configuration);
builder.Services.AddHooklineDispatcher();
builder.Services.AddHooklineTelemetry(builder.Configuration, "hookline-worker");

await builder.Build().RunAsync();
