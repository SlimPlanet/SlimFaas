using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using SlimFaas.Configuration;
using SlimFaas.Endpoints;
using SlimFaas.Streams;

namespace SlimFaas.Extensions;

public static class OpenTelemetryExtensions
{
    public static IServiceCollection AddOpenTelemetry(
        this IServiceCollection services,
        OpenTelemetryConfig config)
    {
        if (!config.Enable)
        {
            return services;
        }

        var resourceBuilder = CreateResourceBuilder(config.ServiceName);

        services.AddOpenTelemetry()
            .WithTracing(tracerProviderBuilder => ConfigureTracing(config, tracerProviderBuilder, resourceBuilder))
            .WithMetrics(meterProviderBuilder => ConfigureMetric(config, meterProviderBuilder, resourceBuilder))
            .WithLogging(loggerProviderBuilder => ConfigureLogging(config, loggerProviderBuilder, resourceBuilder));

        return services;
    }

    private static ResourceBuilder CreateResourceBuilder(string? serviceName)
    {
        var builder = ResourceBuilder.CreateDefault().AddTelemetrySdk();

        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            builder.AddService(serviceName);
        }

        return builder;
    }

    private static void ConfigureTracing(OpenTelemetryConfig config, TracerProviderBuilder tracerProviderBuilder,
        ResourceBuilder resourceBuilder)
    {
        tracerProviderBuilder
            .AddSource(StreamTelemetry.Name)
            .AddAspNetCoreInstrumentation(options =>
            {
                if (config.ExcludedUrls is { Length: > 0 })
                {
                    options.Filter = httpContext =>
                    {
                        var path = httpContext.Request.Path.Value ?? string.Empty;
                        foreach (var excludedUrl in config.ExcludedUrls)
                        {
                            if (path.StartsWith(excludedUrl, StringComparison.OrdinalIgnoreCase))
                            {
                                return false;
                            }
                        }
                        return true;
                    };
                }
            })
            .AddHttpClientInstrumentation()
#pragma warning disable CA2000 // the tracer provider owns and disposes its processors
            .AddProcessor(new OpenTelemetryGlobalRouteRewriteProcessor())
            .SetResourceBuilder(resourceBuilder);
#pragma warning restore CA2000

        if (!string.IsNullOrWhiteSpace(config.ServiceName))
        {
            tracerProviderBuilder.AddSource(config.ServiceName);
        }

        tracerProviderBuilder.AddOtlpExporter(
            !string.IsNullOrWhiteSpace(config.Endpoint)
                ? options => options.Endpoint = new Uri(config.Endpoint)
                : _ => { }
        );

        if (config.EnableConsoleExporter)
        {
            tracerProviderBuilder.AddConsoleExporter();
        }
    }

    private static void ConfigureMetric(OpenTelemetryConfig config, MeterProviderBuilder meterProviderBuilder,
        ResourceBuilder resourceBuilder)
    {
        meterProviderBuilder
            .AddMeter(StreamTelemetry.Name)
            .AddMeter(AdmissionTelemetry.Name)
            .AddMeter(ActivityTelemetry.Name)
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .SetResourceBuilder(resourceBuilder);

        if (!string.IsNullOrWhiteSpace(config.ServiceName))
        {
            meterProviderBuilder.AddMeter(config.ServiceName);
        }

        meterProviderBuilder.AddOtlpExporter(
            !string.IsNullOrWhiteSpace(config.Endpoint)
                ? options => options.Endpoint = new Uri(config.Endpoint)
                : _ => { }
        );

        if (config.EnableConsoleExporter)
        {
            meterProviderBuilder.AddConsoleExporter();
        }
    }

    private static void ConfigureLogging(OpenTelemetryConfig config, LoggerProviderBuilder loggerProviderBuilder,
        ResourceBuilder resourceBuilder)
    {
        loggerProviderBuilder.SetResourceBuilder(resourceBuilder);

        loggerProviderBuilder.AddOtlpExporter(
            !string.IsNullOrWhiteSpace(config.Endpoint)
                ? options => options.Endpoint = new Uri(config.Endpoint)
                : _ => { }
        );

        if (config.EnableConsoleExporter)
        {
            loggerProviderBuilder.AddConsoleExporter();
        }
    }
}
