using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace OtelDemoService;

public static class OpenTelemetryExtensions
{
    public static IServiceCollection AddOtelTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        var serviceName = Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") ?? "OtelDemoService";

        services.AddLogging();
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithMetrics(metrics => metrics
                .AddMeter(Worker.MeterName)
                .AddAspNetCoreInstrumentation()
                .AddRuntimeInstrumentation()
                .AddProcessInstrumentation()
                .AddOtlpExporter(exporterOptions =>
                    ApplyAppSettingsOverrides(exporterOptions, configuration, "metrics")))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddOtlpExporter(exporterOptions =>
                    ApplyAppSettingsOverrides(exporterOptions, configuration, "traces")))
            .WithLogging(
                logging =>
                {
                    logging.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(serviceName));
                    logging.AddOtlpExporter(exporterOptions =>
                            ApplyAppSettingsOverrides(exporterOptions, configuration, "logs"));
                },
                options =>
                {
                    options.IncludeFormattedMessage = true;
                    options.IncludeScopes = true;
                });

        return services;
    }

    private static void ApplyAppSettingsOverrides(OtlpExporterOptions options, IConfiguration configuration,
        string signalSection)
    {
        var section = configuration.GetSection($"otel:{signalSection}");
        var configuredSignal = section["signal"];
        if (string.IsNullOrWhiteSpace(configuredSignal))
        {
            throw new InvalidOperationException($"{section.Path}:signal is required.");
        }

        var signal = configuredSignal.Trim().ToUpperInvariant();
        if (!signal.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            throw new InvalidOperationException($"{section.Path}:signal must contain only letters, digits, or underscores.");
        }

        var configuredSignalPath = section["signalPath"];
        if (string.IsNullOrWhiteSpace(configuredSignalPath))
        {
            throw new InvalidOperationException($"{section.Path}:signalPath is required.");
        }

        var signalPath = configuredSignalPath.Trim();
        if (signalPath.StartsWith("//") || signalPath.Contains('\\')
            || signalPath.Contains('?') || signalPath.Contains('#') || signalPath.Contains(':')
            || string.IsNullOrWhiteSpace(signalPath.Trim('/'))
            || signalPath.Split('/').Any(segment => segment is "." or ".."))
        {
            throw new InvalidOperationException(
                $"{section.Path}:signalPath must be a relative path without a query or fragment.");
        }

        signalPath = "/" + signalPath.TrimStart('/');

        var configuredProtocol = configuration["OTEL_EXPORTER_OTLP_PROTOCOL"];
        if (!string.IsNullOrWhiteSpace(configuredProtocol))
        {
            options.Protocol = configuredProtocol.Trim().ToLowerInvariant() switch
            {
                "grpc" => OtlpExportProtocol.Grpc,
                "http/protobuf" => OtlpExportProtocol.HttpProtobuf,
                _ => throw new InvalidOperationException(
                    $"Unsupported OTEL_EXPORTER_OTLP_PROTOCOL '{configuredProtocol}'. Use 'grpc' or 'http/protobuf'.")
            };
        }

        var signalEndpointKey = $"OTEL_EXPORTER_OTLP_{signal}_ENDPOINT";
        var signalEndpoint = configuration[signalEndpointKey];
        var hasSignalEndpoint = !string.IsNullOrWhiteSpace(signalEndpoint);
        var endpoint = hasSignalEndpoint ? signalEndpoint : configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (hasSignalEndpoint)
        {
            if (!Uri.TryCreate(signalEndpoint, UriKind.Absolute, out var signalEndpointUri))
            {
                throw new InvalidOperationException($"{signalEndpointKey} must be an absolute URI.");
            }

            options.Endpoint = signalEndpointUri;
        }
        else if (!string.IsNullOrWhiteSpace(endpoint))
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri))
            {
                throw new InvalidOperationException("OTEL_EXPORTER_OTLP_ENDPOINT must be an absolute URI.");
            }

            options.Endpoint = options.Protocol == OtlpExportProtocol.HttpProtobuf
                ? new UriBuilder(endpointUri)
                {
                    Path = $"{endpointUri.AbsolutePath.TrimEnd('/')}{signalPath}"
                }.Uri
                : endpointUri;
        }
        else if (options.Protocol == OtlpExportProtocol.HttpProtobuf)
        {
            options.Endpoint = new UriBuilder(options.Endpoint)
            {
                Path = signalPath
            }.Uri;
        }

        var signalHeaders = configuration[$"OTEL_EXPORTER_OTLP_{signal}_HEADERS"];
        var headers = !string.IsNullOrWhiteSpace(signalHeaders)
            ? signalHeaders
            : configuration["OTEL_EXPORTER_OTLP_HEADERS"];
        if (!string.IsNullOrWhiteSpace(headers))
        {
            options.Headers = headers;
        }
    }
}