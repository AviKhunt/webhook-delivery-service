using Hookline.Infrastructure.Delivery;
using Hookline.Infrastructure.Demo;
using Hookline.Infrastructure.Persistence;
using Hookline.Infrastructure.Security;
using Hookline.Infrastructure.Services;
using Hookline.Infrastructure.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Hookline.Infrastructure;

public static class ServiceCollectionExtensions
{
    public const string ConnectionStringName = "Hookline";
    private const string OtlpEndpoint = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string OtlpMetricsEndpoint = "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT";
    private const string OtlpTracesEndpoint = "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT";

    /// <summary>Longer than the request timeout, so requests in flight can finish during a deploy.</summary>
    private static readonly TimeSpan ShutdownMargin = TimeSpan.FromSeconds(10);

    /// <summary>Registers storage and application services. Bad configuration stops the app at startup.</summary>
    public static IServiceCollection AddHookline(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<HooklineOptions>().Bind(configuration.GetSection(HooklineOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<DispatcherOptions>().Bind(configuration.GetSection(DispatcherOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();

        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"ConnectionStrings:{ConnectionStringName} is not configured.");
        }

        services.AddSingleton(provider => CreateDataSource(
            connectionString, provider.GetRequiredService<IOptions<HooklineOptions>>().Value));
        services.AddDbContext<HooklineDbContext>((provider, options) => options
            .UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>())
            .UseSnakeCaseNamingConvention());

        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.AddSingleton<HooklineMetrics>();
        services.AddSingleton<SecretProtector>();
        services.AddSingleton<ApiKeyIssuer>();
        services.AddSingleton<DeliveryQueue>();
        services.AddScoped<TenantService>();
        services.AddScoped<EndpointService>();
        services.AddScoped<MessageService>();
        services.AddScoped<DeliveryService>();
        return services;
    }

    public static IServiceCollection AddHooklineDispatcher(this IServiceCollection services)
    {
        services.AddSingleton<WebhookSender>();
        services.AddHostedService<DeliveryDispatcher>();
        services.AddHostedService<MaintenanceService>();
        services.AddOptions<HostOptions>().Configure<IOptions<DispatcherOptions>>(
            (host, dispatcher) => host.ShutdownTimeout = dispatcher.Value.RequestTimeout + ShutdownMargin);
        return services;
    }

    /// <summary>Registers the public demo. It stays off until it has a public URL.</summary>
    public static IServiceCollection AddHooklineDemo(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(DemoOptions.SectionName);
        services.AddOptions<DemoOptions>().Bind(section).ValidateDataAnnotations().ValidateOnStart();
        if (!string.IsNullOrWhiteSpace(section[nameof(DemoOptions.PublicUrl)]))
        {
            services.AddSingleton<DemoShops>();
            services.AddHostedService(provider => provider.GetRequiredService<DemoShops>());
        }

        return services;
    }

    /// <summary>Exports metrics, traces or both over OTLP, depending on which standard endpoint variables are set.</summary>
    public static IServiceCollection AddHooklineTelemetry(
        this IServiceCollection services,
        IConfiguration configuration,
        string serviceName,
        Action<MeterProviderBuilder>? configureMetrics = null,
        Action<TracerProviderBuilder>? configureTracing = null)
    {
        var exportMetrics = IsSet(OtlpEndpoint) || IsSet(OtlpMetricsEndpoint);
        var exportTraces = IsSet(OtlpEndpoint) || IsSet(OtlpTracesEndpoint);
        if (!exportMetrics && !exportTraces)
        {
            return services;
        }

        var telemetry = services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService(serviceName));
        if (exportMetrics)
        {
            telemetry.WithMetrics(metrics =>
            {
                metrics.AddMeter(HooklineMetrics.MeterName, "Npgsql", "System.Runtime");
                configureMetrics?.Invoke(metrics);
            });
        }

        if (exportTraces)
        {
            telemetry.WithTracing(tracing =>
            {
                tracing.AddNpgsql();
                configureTracing?.Invoke(tracing);
            });
        }

        telemetry.UseOtlpExporter();
        return services;

        bool IsSet(string variable) => !string.IsNullOrWhiteSpace(configuration[variable]);
    }

    private static NpgsqlDataSource CreateDataSource(string connectionString, HooklineOptions options)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.ConnectionStringBuilder.MaxPoolSize = options.MaxDatabaseConnections;

        // Kerberos is not used, and trying it first logs an error in images that do not ship its library.
        builder.ConnectionStringBuilder.GssEncryptionMode = GssEncryptionMode.Disable;
        return builder.Build();
    }
}
