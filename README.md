# OpenTelemetry demo service

The worker exports its logs and `worker.iterations` counter using OTLP. ASP.NET Core request traces and server duration metrics are also exported for Kestrel requests. The metrics pipeline includes .NET runtime metrics and process metrics such as GC allocation and heap data, and process memory usage. All signals use the service name `OtelDemoService` by default; set `OTEL_SERVICE_NAME` to override it.

## Fibonacci endpoint

The service runs on the Generic Host and configures Kestrel and routing explicitly in `Program.cs`; it does not use `WebApplication`. When launched by the Windows Service Control Manager, it uses the Windows Service lifetime, and it can also run interactively for development. Kestrel exposes `GET /foo`. Each request calculates 1–32 Fibonacci terms starting with `0, 1` and returns only the final term as a JSON number. The service calculates terms with rolling values rather than allocating an array. Every term is logged as a `Fibonacci step` record inside one logging scope for that request; the scope includes a unique `SequenceId` that is not included in the response.

Kestrel's listener is configured in `appsettings.json` under `Kestrel:Endpoints`. The default is `http://127.0.0.1:5000`; override it in configuration or with the `Kestrel__Endpoints__Http__Url` environment variable, then request the endpoint:

```sh
export Kestrel__Endpoints__Http__Url=http://127.0.0.1:5000
dotnet run --project src/OtelDemoService/OtelDemoService.csproj
curl http://localhost:5000/foo
```

### Install as a Windows Service

Publish the service to a directory on Windows, then register its executable with the Service Control Manager. Run the following in an elevated PowerShell session, changing the publish path as needed:

```powershell
dotnet publish src/OtelDemoService/OtelDemoService.csproj -c Release -o C:\Services\OtelDemoService
New-Service -Name OtelDemoService `
  -BinaryPathName 'C:\Services\OtelDemoService\OtelDemoService.exe' `
  -StartupType Automatic
Start-Service OtelDemoService
```

The service reads `appsettings.json` from its published application directory. Configure its listening address in the `Kestrel:Endpoints` section or with `Kestrel__Endpoints__Http__Url`; ensure the service account has access to the configured certificate, OTLP credentials, and network endpoints. To remove the service, stop it and run `sc.exe delete OtelDemoService`.

## Configure an OTLP receiver

The OpenTelemetry SDK defaults to OTLP/gRPC at `http://localhost:4317`. Point the service at an OTLP-compatible receiver with the standard environment variables. For example, for an OTLP/HTTP receiver listening on port `4318`:

```sh
export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318
export OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
export OTEL_SERVICE_NAME=OtelDemoService
dotnet run --project src/OtelDemoService/OtelDemoService.csproj
```

When using OTLP/HTTP, the SDK sends logs, metrics, and traces to `/v1/logs`, `/v1/metrics`, and `/v1/traces` under the configured endpoint. For a gRPC receiver, use `OTEL_EXPORTER_OTLP_PROTOCOL=grpc` and its OTLP/gRPC endpoint, commonly `http://localhost:4317`. Signal-specific settings such as `OTEL_EXPORTER_OTLP_LOGS_ENDPOINT`, `OTEL_EXPORTER_OTLP_METRICS_ENDPOINT`, and `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` can be used when the receiver uses different endpoints.

## Configure with appsettings

The SDK reads `OTEL_EXPORTER_OTLP_*` values from process environment variables automatically. This service also accepts the same standard keys in `appsettings.json` for deployments that prefer file-based configuration:

```json
{
  "OTEL_EXPORTER_OTLP_ENDPOINT": "https://collector.example.com/otlp",
  "OTEL_EXPORTER_OTLP_PROTOCOL": "http/protobuf",
  "OTEL_EXPORTER_OTLP_HEADERS": "Authorization=Bearer <token>"
}
```

For `http/protobuf`, `OTEL_EXPORTER_OTLP_ENDPOINT` is a base URL; the service appends `/v1/logs`, `/v1/metrics`, and `/v1/traces` for the respective signals. Signal-specific settings such as `OTEL_EXPORTER_OTLP_LOGS_ENDPOINT`, `OTEL_EXPORTER_OTLP_METRICS_ENDPOINT`, and `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` are used as provided. For `grpc`, the endpoint is used as provided. `OTEL_EXPORTER_OTLP_HEADERS` uses OTLP header syntax (`name=value` pairs separated by commas); use it for receiver authorization when required.

Configure the signal name and relative HTTP path separately for each exporter in `appsettings.json`:

```json
{
  "otel": {
    "logs": { "signal": "LOGS", "signalPath": "v1/logs" },
    "metrics": { "signal": "METRICS", "signalPath": "v1/metrics" },
    "traces": { "signal": "TRACES", "signalPath": "v1/traces" }
  }
}
```

Each exporter requires its `signal` and `signalPath` settings; the values shown above are supplied by the checked-in `appsettings.json`, not by method-level fallbacks. Override them using configuration environment variables such as `otel__logs__signalPath`. The signal name selects `OTEL_EXPORTER_OTLP_<SIGNAL>_ENDPOINT` and `OTEL_EXPORTER_OTLP_<SIGNAL>_HEADERS` keys; it does not change the telemetry type or filter logger categories. For OTLP/HTTP, the configured path is appended to the common endpoint, or applied to the SDK-provided endpoint when no common endpoint is set. Signal-specific endpoints are complete URLs and take precedence over the path; paths do not change gRPC endpoints. The former `OpenTelemetry:Otlp:SignalPaths` mapping is no longer used.

Environment variables take precedence over matching values in `appsettings.json`; when no endpoint is configured, the SDK's endpoint defaults remain in effect. The appsettings override exists because the exporter itself reads process environment variables, not arbitrary host configuration providers. Do not commit credentials: provide headers with user secrets (`dotnet user-secrets set "OTEL_EXPORTER_OTLP_HEADERS" "Authorization=Bearer <token>" --project src/OtelDemoService/OtelDemoService.csproj`) or a protected environment variable instead.

## Verify exports

Build the service and run the integration smoke test. The test starts in-process OTLP/HTTP receivers, validates standard environment-variable configuration, authenticated appsettings configuration, custom per-signal paths (including an environment override), a complete signal-specific endpoint override, SDK endpoint defaults, and rejection of missing or empty signal settings. It also checks worker telemetry, .NET runtime and process metrics, Kestrel request traces and duration metrics, `/foo` responses, and scoped step logs.

```sh
dotnet build
dotnet run --project tests/OtelDemoService.IntegrationTests/OtelDemoService.IntegrationTests.csproj --no-build
```