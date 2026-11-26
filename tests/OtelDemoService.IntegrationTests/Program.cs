using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class Program
{
    private const string ServiceName = "OtelSmokeTest";

    public static async Task<int> Main()
    {
        var repositoryRoot = FindRepositoryRoot();
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var serviceAssembly = Path.Combine(repositoryRoot, "src", "OtelDemoService", "bin", configuration,
            "net10.0", "OtelDemoService.dll");
        if (!File.Exists(serviceAssembly))
        {
            throw new FileNotFoundException("Build the service before running the integration smoke test.", serviceAssembly);
        }

        var logs = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var traces = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedLogs = new ConcurrentQueue<CapturedPayload>();
        var capturedMetrics = new ConcurrentQueue<CapturedPayload>();
        var capturedTraces = new ConcurrentQueue<CapturedPayload>();
        var receiverCancellation = new CancellationTokenSource();
        var receiver = new HttpListener();
        var port = GetAvailablePort();
        receiver.Prefixes.Add($"http://127.0.0.1:{port}/");
        var receiverTask = Task.CompletedTask;

        Process? service = null;
        try
        {
            receiver.Start();
            receiverTask = ReceiveRequestsAsync(receiver, logs, metrics, traces, receiverCancellation.Token,
                capturedLogs, capturedMetrics, capturedTraces);
            var address = $"http://127.0.0.1:{port}";
            var applicationPort = GetAvailablePort();

            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(serviceAssembly)!
            };
            startInfo.ArgumentList.Add(serviceAssembly);
            startInfo.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = address;
            startInfo.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            startInfo.Environment["OTEL_METRIC_EXPORT_INTERVAL"] = "1000";
            startInfo.Environment["OTEL_BSP_SCHEDULE_DELAY"] = "1000";
            startInfo.Environment["OTEL_SERVICE_NAME"] = ServiceName;
            startInfo.Environment["Kestrel__Endpoints__Http__Url"] = $"http://127.0.0.1:{applicationPort}";
            startInfo.Environment.Remove("ASPNETCORE_URLS");
            startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_LOGS_ENDPOINT");
            startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_METRICS_ENDPOINT");
            startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT");
            startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_HEADERS");
            startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_LOGS_HEADERS");
            startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_METRICS_HEADERS");
            startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_TRACES_HEADERS");
            startInfo.Environment.Remove("otel__logs__signal");
            startInfo.Environment.Remove("otel__logs__signalPath");
            startInfo.Environment.Remove("otel__metrics__signal");
            startInfo.Environment.Remove("otel__metrics__signalPath");
            startInfo.Environment.Remove("otel__traces__signal");
            startInfo.Environment.Remove("otel__traces__signalPath");
            startInfo.Environment.Remove("OpenTelemetry__Otlp__Endpoint");
            startInfo.Environment.Remove("OpenTelemetry__Otlp__Protocol");
            startInfo.Environment.Remove("OpenTelemetry__Otlp__Headers");

            service = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the service.");
            using var httpClient = new HttpClient();
            var endpoint = new Uri($"http://127.0.0.1:{applicationPort}/foo");
            var fooResponses = await Task.WhenAll(
                GetFooResponseAsync(httpClient, endpoint, service),
                GetFooResponseAsync(httpClient, endpoint, service));
            var exports = Task.WhenAll(logs.Task, metrics.Task, traces.Task);
            var processExit = service.WaitForExitAsync();
            var timeout = Task.Delay(TimeSpan.FromSeconds(45));
            var completed = await Task.WhenAny(exports, processExit, timeout);
            if (completed == processExit)
            {
                throw new InvalidOperationException($"Service exited before exporting telemetry (exit code {service.ExitCode}).");
            }

            if (completed == timeout)
            {
                throw new TimeoutException("Timed out waiting for OTLP logs, metrics, and traces.");
            }

            var payloads = await exports;
            AssertContains(payloads[0].Payload, ServiceName, "logs service identity");
            AssertContains(payloads[0].Payload, "Worker running at:", "worker log record");
            AssertContains(payloads[1].Payload, ServiceName, "metrics service identity");
            AssertContains(payloads[1].Payload, "worker.iterations", "worker iteration counter");
            AssertContains(payloads[2].Payload, ServiceName, "traces service identity");
            AssertContains(payloads[2].Payload, "GET", "Kestrel request method");
            AssertContains(payloads[2].Payload, "/foo", "Kestrel request span");
            AssertEqual(payloads[0].Path, "/v1/logs", "environment-configured logs endpoint");
            AssertEqual(payloads[1].Path, "/v1/metrics", "environment-configured metrics endpoint");
            AssertEqual(payloads[2].Path, "/v1/traces", "environment-configured traces endpoint");
            await AssertRequestMetricReceivedAsync(capturedMetrics);
            await AssertRuntimeAndProcessMetricsReceivedAsync(capturedMetrics);
            foreach (var response in fooResponses)
            {
                AssertFibonacciResponse(response);
            }

            await AssertFooLogsReceivedAsync(capturedLogs, fooResponses);

            await StopServiceAsync(service);
            await RunAppSettingsScenarioAsync(serviceAssembly);
            await RunSignalSpecificEndpointScenarioAsync(serviceAssembly);
            await RunDefaultHttpEndpointScenarioAsync(serviceAssembly);
            await AssertSignalSettingsAreRequiredAsync(serviceAssembly);
            Console.WriteLine("OTLP smoke test passed: configured and default endpoints, custom paths, and signal-specific exports were received.");
            return 0;
        }
        finally
        {
            if (service is { HasExited: false })
            {
                service.Kill(entireProcessTree: true);
                await service.WaitForExitAsync();
            }

            receiverCancellation.Cancel();
            receiver.Close();
            await receiverTask;
            receiverCancellation.Dispose();
            service?.Dispose();
        }
    }

    private static async Task RunAppSettingsScenarioAsync(string serviceAssembly)
    {
        const string authorization = "Authorization=Bearer integration-test-token";
        var logs = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var traces = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedMetrics = new ConcurrentQueue<CapturedPayload>();
        using var receiverCancellation = new CancellationTokenSource();
        using var receiver = new HttpListener();
        var port = GetAvailablePort();
        receiver.Prefixes.Add($"http://127.0.0.1:{port}/");
        var receiverTask = Task.CompletedTask;
        var settingsDirectory = Path.Combine(AppContext.BaseDirectory, $"otlp-smoke-{Guid.NewGuid():N}");
        Process? service = null;

        try
        {
            Directory.CreateDirectory(settingsDirectory);
            var endpoint = $"http://127.0.0.1:{port}/collector/otlp";
            var applicationPort = GetAvailablePort();
            var settings = new
            {
                OTEL_EXPORTER_OTLP_ENDPOINT = endpoint,
                OTEL_EXPORTER_OTLP_PROTOCOL = "grpc",
                OTEL_EXPORTER_OTLP_HEADERS = authorization,
                otel = new
                {
                    logs = new { signal = "AUDIT", signalPath = "custom/logs" },
                    metrics = new { signal = "METRICS", signalPath = "/appsettings/metrics" },
                    traces = new { signal = "TRACES", signalPath = "/custom/traces" }
                },
                OTEL_EXPORTER_OTLP_AUDIT_HEADERS = "Authorization=Bearer audit-token",
                Kestrel = new
                {
                    Endpoints = new
                    {
                        Http = new { Url = $"http://127.0.0.1:{applicationPort}" }
                    }
                }
            };
            await File.WriteAllTextAsync(Path.Combine(settingsDirectory, "appsettings.json"),
                JsonSerializer.Serialize(settings));

            receiver.Start();
            receiverTask = ReceiveRequestsAsync(receiver, logs, metrics, traces, receiverCancellation.Token,
                capturedMetrics: capturedMetrics);

            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                WorkingDirectory = settingsDirectory
            };
            startInfo.ArgumentList.Add(serviceAssembly);
            startInfo.Environment.Remove("ASPNETCORE_URLS");
            foreach (var variable in new[]
                     {
                         "OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_EXPORTER_OTLP_PROTOCOL", "OTEL_EXPORTER_OTLP_HEADERS",
                         "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", "OTEL_EXPORTER_OTLP_LOGS_HEADERS",
                         "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
                         "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
                         "OTEL_EXPORTER_OTLP_AUDIT_ENDPOINT", "OTEL_EXPORTER_OTLP_AUDIT_HEADERS",
                         "otel__logs__signal", "otel__logs__signalPath",
                         "otel__metrics__signal", "otel__metrics__signalPath",
                         "otel__traces__signal", "otel__traces__signalPath",
                         "Kestrel__Endpoints__Http__Url"
                     })
            {
                startInfo.Environment.Remove(variable);
            }

            startInfo.Environment["OTEL_METRIC_EXPORT_INTERVAL"] = "1000";
            startInfo.Environment["OTEL_BSP_SCHEDULE_DELAY"] = "1000";
            startInfo.Environment["OTEL_SERVICE_NAME"] = ServiceName;
            startInfo.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            startInfo.Environment["otel__metrics__signalPath"] = "environment/metrics";

            service = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the service.");
            using var httpClient = new HttpClient();
            var fooResponse = await GetFooResponseAsync(httpClient,
                new Uri($"http://127.0.0.1:{applicationPort}/foo"), service);
            AssertFibonacciResponse(fooResponse);
            var exports = Task.WhenAll(logs.Task, metrics.Task, traces.Task);
            var processExit = service.WaitForExitAsync();
            var timeout = Task.Delay(TimeSpan.FromSeconds(45));
            var completed = await Task.WhenAny(exports, processExit, timeout);
            if (completed == processExit)
            {
                throw new InvalidOperationException(
                    $"Service exited before exporting appsettings telemetry (exit code {service.ExitCode}).");
            }

            if (completed == timeout)
            {
                throw new TimeoutException("Timed out waiting for authenticated OTLP logs, metrics, and traces.");
            }

            var payloads = await exports;
            AssertContains(payloads[0].Payload, ServiceName, "appsettings logs service identity");
            AssertContains(payloads[0].Payload, "Worker running at:", "appsettings worker log record");
            AssertContains(payloads[1].Payload, ServiceName, "appsettings metrics service identity");
            AssertContains(payloads[1].Payload, "worker.iterations", "appsettings worker iteration counter");
            AssertContains(payloads[2].Payload, ServiceName, "appsettings traces service identity");
            AssertContains(payloads[2].Payload, "GET", "appsettings Kestrel request method");
            AssertContains(payloads[2].Payload, "/foo", "appsettings Kestrel request span");
            AssertEqual(payloads[0].Path, "/collector/otlp/custom/logs", "appsettings logs path");
            AssertEqual(payloads[1].Path, "/collector/otlp/environment/metrics", "environment-overridden metrics path");
            AssertEqual(payloads[2].Path, "/collector/otlp/custom/traces", "appsettings traces path");
            AssertEqual(payloads[0].Authorization, "Bearer audit-token", "configured signal logs authorization header");
            AssertEqual(payloads[1].Authorization, "Bearer integration-test-token", "metrics authorization header");
            AssertEqual(payloads[2].Authorization, "Bearer integration-test-token", "traces authorization header");
            await AssertRequestMetricReceivedAsync(capturedMetrics);

            await StopServiceAsync(service);
        }
        finally
        {
            if (service is { HasExited: false })
            {
                service.Kill(entireProcessTree: true);
                await service.WaitForExitAsync();
            }

            receiverCancellation.Cancel();
            receiver.Close();
            await receiverTask;
            service?.Dispose();
            if (Directory.Exists(settingsDirectory))
            {
                Directory.Delete(settingsDirectory, recursive: true);
            }
        }
    }

    private static async Task RunSignalSpecificEndpointScenarioAsync(string serviceAssembly)
    {
        var logs = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var traces = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var receiverCancellation = new CancellationTokenSource();
        using var receiver = new HttpListener();
        var port = GetAvailablePort();
        receiver.Prefixes.Add($"http://127.0.0.1:{port}/");
        var receiverTask = Task.CompletedTask;
        var settingsDirectory = Path.Combine(AppContext.BaseDirectory, $"otlp-signal-endpoint-{Guid.NewGuid():N}");
        Process? service = null;

        try
        {
            Directory.CreateDirectory(settingsDirectory);
            var applicationPort = GetAvailablePort();
            var settings = new
            {
                OTEL_EXPORTER_OTLP_ENDPOINT = $"http://127.0.0.1:{port}/common",
                OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf",
                OTEL_EXPORTER_OTLP_CUSTOMTRACE_ENDPOINT = $"http://127.0.0.1:{port}/explicit/traces",
                otel = new
                {
                    logs = new { signal = "LOGS", signalPath = "v1/logs" },
                    metrics = new { signal = "METRICS", signalPath = "v1/metrics" },
                    traces = new { signal = "CUSTOMTRACE", signalPath = "mapped/traces" }
                },
                Kestrel = new
                {
                    Endpoints = new
                    {
                        Http = new { Url = $"http://127.0.0.1:{applicationPort}" }
                    }
                }
            };
            await File.WriteAllTextAsync(Path.Combine(settingsDirectory, "appsettings.json"),
                JsonSerializer.Serialize(settings));

            receiver.Start();
            receiverTask = ReceiveRequestsAsync(receiver, logs, metrics, traces, receiverCancellation.Token);

            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                WorkingDirectory = settingsDirectory
            };
            startInfo.ArgumentList.Add(serviceAssembly);
            startInfo.Environment.Remove("ASPNETCORE_URLS");
            foreach (var variable in new[]
                     {
                         "OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_EXPORTER_OTLP_PROTOCOL", "OTEL_EXPORTER_OTLP_HEADERS",
                         "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", "OTEL_EXPORTER_OTLP_LOGS_HEADERS",
                         "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
                         "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
                         "OTEL_EXPORTER_OTLP_CUSTOMTRACE_ENDPOINT", "OTEL_EXPORTER_OTLP_CUSTOMTRACE_HEADERS",
                         "otel__logs__signal", "otel__logs__signalPath",
                         "otel__metrics__signal", "otel__metrics__signalPath",
                         "otel__traces__signal", "otel__traces__signalPath",
                         "Kestrel__Endpoints__Http__Url"
                     })
            {
                startInfo.Environment.Remove(variable);
            }

            startInfo.Environment["OTEL_METRIC_EXPORT_INTERVAL"] = "1000";
            startInfo.Environment["OTEL_BSP_SCHEDULE_DELAY"] = "1000";
            startInfo.Environment["OTEL_SERVICE_NAME"] = ServiceName;

            service = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the service.");
            using var httpClient = new HttpClient();
            var fooResponse = await GetFooResponseAsync(httpClient,
                new Uri($"http://127.0.0.1:{applicationPort}/foo"), service);
            AssertFibonacciResponse(fooResponse);

            var exports = Task.WhenAll(logs.Task, metrics.Task, traces.Task);
            var processExit = service.WaitForExitAsync();
            var timeout = Task.Delay(TimeSpan.FromSeconds(45));
            var completed = await Task.WhenAny(exports, processExit, timeout);
            if (completed == processExit)
            {
                throw new InvalidOperationException(
                    $"Service exited before exporting signal-specific telemetry (exit code {service.ExitCode}).");
            }

            if (completed == timeout)
            {
                throw new TimeoutException("Timed out waiting for signal-specific OTLP exports.");
            }

            var payloads = await exports;
            AssertContains(payloads[0].Payload, "Worker running at:", "signal-specific scenario worker log");
            AssertContains(payloads[1].Payload, "worker.iterations", "signal-specific scenario worker counter");
            AssertContains(payloads[2].Payload, "/foo", "signal-specific scenario request span");
            AssertEqual(payloads[0].Path, "/common/v1/logs", "common logs endpoint");
            AssertEqual(payloads[1].Path, "/common/v1/metrics", "common metrics endpoint");
            AssertEqual(payloads[2].Path, "/explicit/traces", "signal-specific traces endpoint");

            await StopServiceAsync(service);
        }
        finally
        {
            if (service is { HasExited: false })
            {
                service.Kill(entireProcessTree: true);
                await service.WaitForExitAsync();
            }

            receiverCancellation.Cancel();
            receiver.Close();
            await receiverTask;
            service?.Dispose();
            if (Directory.Exists(settingsDirectory))
            {
                Directory.Delete(settingsDirectory, recursive: true);
            }
        }
    }

    private static async Task RunDefaultHttpEndpointScenarioAsync(string serviceAssembly)
    {
        var logs = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var traces = new TaskCompletionSource<CapturedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedMetrics = new ConcurrentQueue<CapturedPayload>();
        using var receiverCancellation = new CancellationTokenSource();
        using var receiver = new HttpListener();
        receiver.Prefixes.Add("http://localhost:4318/");
        var receiverTask = Task.CompletedTask;
        var settingsDirectory = Path.Combine(AppContext.BaseDirectory, $"otlp-default-endpoint-{Guid.NewGuid():N}");
        Process? service = null;

        try
        {
            Directory.CreateDirectory(settingsDirectory);
            var applicationPort = GetAvailablePort();
            var settings = new
            {
                OTEL_EXPORTER_OTLP_ENDPOINT = "",
                OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf",
                otel = new
                {
                    logs = new { signal = "LOGS", signalPath = "v1/logs" },
                    metrics = new { signal = "METRICS", signalPath = "v1/metrics" },
                    traces = new { signal = "TRACES", signalPath = "v1/traces" }
                },
                Kestrel = new
                {
                    Endpoints = new
                    {
                        Http = new { Url = $"http://127.0.0.1:{applicationPort}" }
                    }
                }
            };
            await File.WriteAllTextAsync(Path.Combine(settingsDirectory, "appsettings.json"),
                JsonSerializer.Serialize(settings));

            receiver.Start();
            receiverTask = ReceiveRequestsAsync(receiver, logs, metrics, traces, receiverCancellation.Token,
                capturedMetrics: capturedMetrics);

            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                WorkingDirectory = settingsDirectory
            };
            startInfo.ArgumentList.Add(serviceAssembly);
            startInfo.Environment.Remove("ASPNETCORE_URLS");
            foreach (var variable in new[]
                     {
                         "OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_EXPORTER_OTLP_PROTOCOL", "OTEL_EXPORTER_OTLP_HEADERS",
                         "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", "OTEL_EXPORTER_OTLP_LOGS_HEADERS",
                         "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
                         "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
                         "otel__logs__signal", "otel__logs__signalPath",
                         "otel__metrics__signal", "otel__metrics__signalPath",
                         "otel__traces__signal", "otel__traces__signalPath",
                         "Kestrel__Endpoints__Http__Url"
                     })
            {
                startInfo.Environment.Remove(variable);
            }

            startInfo.Environment["OTEL_METRIC_EXPORT_INTERVAL"] = "1000";
            startInfo.Environment["OTEL_BSP_SCHEDULE_DELAY"] = "1000";
            startInfo.Environment["OTEL_SERVICE_NAME"] = ServiceName;

            service = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the service.");
            using var httpClient = new HttpClient();
            var fooResponse = await GetFooResponseAsync(httpClient,
                new Uri($"http://127.0.0.1:{applicationPort}/foo"), service);
            AssertFibonacciResponse(fooResponse);

            var exports = Task.WhenAll(logs.Task, metrics.Task, traces.Task);
            var processExit = service.WaitForExitAsync();
            var timeout = Task.Delay(TimeSpan.FromSeconds(45));
            var completed = await Task.WhenAny(exports, processExit, timeout);
            if (completed == processExit)
            {
                throw new InvalidOperationException(
                    $"Service exited before exporting to the SDK default endpoint (exit code {service.ExitCode}).");
            }

            if (completed == timeout)
            {
                throw new TimeoutException("Timed out waiting for exports to the SDK default HTTP endpoint.");
            }

            var payloads = await exports;
            AssertContains(payloads[0].Payload, "Worker running at:", "default endpoint worker log");
            AssertContains(payloads[1].Payload, "worker.iterations", "default endpoint worker counter");
            AssertContains(payloads[2].Payload, "/foo", "default endpoint request span");
            AssertEqual(payloads[0].Path, "/v1/logs", "SDK default logs endpoint");
            AssertEqual(payloads[1].Path, "/v1/metrics", "SDK default metrics endpoint");
            AssertEqual(payloads[2].Path, "/v1/traces", "SDK default traces endpoint");
            await AssertRequestMetricReceivedAsync(capturedMetrics);

            await StopServiceAsync(service);
        }
        finally
        {
            if (service is { HasExited: false })
            {
                service.Kill(entireProcessTree: true);
                await service.WaitForExitAsync();
            }

            receiverCancellation.Cancel();
            receiver.Close();
            await receiverTask;
            service?.Dispose();
            if (Directory.Exists(settingsDirectory))
            {
                Directory.Delete(settingsDirectory, recursive: true);
            }
        }
    }

    private static async Task AssertSignalSettingsAreRequiredAsync(string serviceAssembly)
    {
        await AssertInvalidSignalSettingsAsync(serviceAssembly, "missing-signal-path",
            new Dictionary<string, object?> { ["signal"] = "LOGS" }, "otel:logs:signalPath is required.");
        await AssertInvalidSignalSettingsAsync(serviceAssembly, "empty-signal-name",
            new Dictionary<string, object?> { ["signal"] = "", ["signalPath"] = "v1/logs" },
            "otel:logs:signal is required.");
    }

    private static async Task AssertInvalidSignalSettingsAsync(string serviceAssembly, string scenario,
        Dictionary<string, object?> logSettings, string expectedMessage)
    {
        var settingsDirectory = Path.Combine(AppContext.BaseDirectory, $"otlp-{scenario}-{Guid.NewGuid():N}");
        Process? service = null;

        try
        {
            Directory.CreateDirectory(settingsDirectory);
            var applicationPort = GetAvailablePort();
            var settings = new
            {
                OTEL_EXPORTER_OTLP_ENDPOINT = "http://127.0.0.1:4318",
                OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf",
                otel = new
                {
                    logs = logSettings,
                    metrics = new { signal = "METRICS", signalPath = "v1/metrics" },
                    traces = new { signal = "TRACES", signalPath = "v1/traces" }
                },
                Kestrel = new
                {
                    Endpoints = new
                    {
                        Http = new { Url = $"http://127.0.0.1:{applicationPort}" }
                    }
                }
            };
            await File.WriteAllTextAsync(Path.Combine(settingsDirectory, "appsettings.json"),
                JsonSerializer.Serialize(settings));

            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = settingsDirectory
            };
            startInfo.ArgumentList.Add(serviceAssembly);
            startInfo.Environment.Remove("ASPNETCORE_URLS");
            foreach (var variable in new[]
                     {
                         "OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_EXPORTER_OTLP_PROTOCOL", "OTEL_EXPORTER_OTLP_HEADERS",
                         "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", "OTEL_EXPORTER_OTLP_LOGS_HEADERS",
                         "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
                         "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
                         "otel__logs__signal", "otel__logs__signalPath",
                         "otel__metrics__signal", "otel__metrics__signalPath",
                         "otel__traces__signal", "otel__traces__signalPath",
                         "Kestrel__Endpoints__Http__Url"
                     })
            {
                startInfo.Environment.Remove(variable);
            }

            service = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the service.");
            var standardOutput = service.StandardOutput.ReadToEndAsync();
            var standardError = service.StandardError.ReadToEndAsync();
            var processExit = service.WaitForExitAsync();
            if (await Task.WhenAny(processExit, Task.Delay(TimeSpan.FromSeconds(10))) != processExit)
            {
                service.Kill(entireProcessTree: true);
                await processExit;
                throw new InvalidOperationException(
                    $"Service did not reject invalid configuration for {scenario}.");
            }

            var output = await standardOutput + await standardError;
            if (service.ExitCode == 0 || !output.Contains(expectedMessage, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Expected startup to reject {scenario} with '{expectedMessage}', but got exit code {service.ExitCode}: {output}");
            }
        }
        finally
        {
            if (service is { HasExited: false })
            {
                service.Kill(entireProcessTree: true);
                await service.WaitForExitAsync();
            }

            service?.Dispose();
            if (Directory.Exists(settingsDirectory))
            {
                Directory.Delete(settingsDirectory, recursive: true);
            }
        }
    }

    private static async Task<long> GetFooResponseAsync(HttpClient client, Uri endpoint, Process service)
    {
        var timeout = Stopwatch.StartNew();
        while (true)
        {
            if (service.HasExited)
            {
                throw new InvalidOperationException(
                    $"Service exited before /foo became available (exit code {service.ExitCode}).");
            }

            try
            {
                using var response = await client.GetAsync(endpoint);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<long>();
            }
            catch (HttpRequestException) when (timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(100);
            }
        }
    }

    private static void AssertFibonacciResponse(long finalValue)
    {
        if (GetFibonacciFinalSteps(finalValue).Count == 0)
        {
            throw new InvalidOperationException($"The /foo response value {finalValue} is not a valid final Fibonacci term for 1–32 terms.");
        }
    }

    private static async Task AssertFooLogsReceivedAsync(ConcurrentQueue<CapturedPayload> capturedLogs,
        IReadOnlyCollection<long> responses)
    {
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(15))
        {
            var exportedLogs = string.Join(string.Empty,
                capturedLogs.Select(payload => Encoding.UTF8.GetString(payload.Payload)));
            var scopeIds = Regex.Matches(exportedLogs,
                    @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
                .Cast<Match>()
                .Select(match => match.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            var allStepsReceived = responses.All(finalValue => HasLoggedFibonacciSequence(exportedLogs, finalValue));

            if (scopeIds >= responses.Count && allStepsReceived)
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("Timed out waiting for Fibonacci final-step logs and distinct scope IDs in OTLP payloads.");
    }

    private static bool HasLoggedFibonacciSequence(string exportedLogs, long finalValue)
    {
        foreach (var finalStep in GetFibonacciFinalSteps(finalValue))
        {
            long previous = 0;
            long current = 1;
            var allStepsReceived = true;
            for (var index = 0; index < finalStep; index++)
            {
                var value = index switch
                {
                    0 => 0,
                    1 => 1,
                    _ => previous + current
                };
                if (!exportedLogs.Contains($"Fibonacci step {index + 1}: {value}", StringComparison.Ordinal))
                {
                    allStepsReceived = false;
                    break;
                }

                if (index >= 2)
                {
                    previous = current;
                    current = value;
                }
            }

            if (allStepsReceived)
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<int> GetFibonacciFinalSteps(long finalValue)
    {
        var steps = new List<int>();
        long previous = 0;
        long current = 1;
        for (var index = 0; index < 32; index++)
        {
            var value = index switch
            {
                0 => 0,
                1 => 1,
                _ => previous + current
            };
            if (value == finalValue)
            {
                steps.Add(index + 1);
            }

            if (index >= 2)
            {
                previous = current;
                current = value;
            }
        }

        return steps;
    }

    private static async Task AssertRequestMetricReceivedAsync(ConcurrentQueue<CapturedPayload> capturedMetrics)
    {
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(15))
        {
            var exportedMetrics = string.Join(string.Empty,
                capturedMetrics.Select(payload => Encoding.UTF8.GetString(payload.Payload)));
            if (exportedMetrics.Contains("http.server.request.duration", StringComparison.Ordinal)
                || exportedMetrics.Contains("http.server.duration", StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("Timed out waiting for the Kestrel request duration metric in OTLP payloads.");
    }

    private static async Task AssertRuntimeAndProcessMetricsReceivedAsync(
        ConcurrentQueue<CapturedPayload> capturedMetrics)
    {
        var timeout = Stopwatch.StartNew();
        var exportedMetrics = string.Empty;
        while (timeout.Elapsed < TimeSpan.FromSeconds(15))
        {
            exportedMetrics = string.Join(string.Empty,
                capturedMetrics.Select(payload => Encoding.UTF8.GetString(payload.Payload)));
            var hasRuntimeMetric = exportedMetrics.Contains("dotnet.gc.heap.total_allocated", StringComparison.Ordinal);
            var hasProcessMetric = exportedMetrics.Contains("process.memory.usage", StringComparison.Ordinal);
            if (hasRuntimeMetric && hasProcessMetric)
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("Timed out waiting for .NET runtime and process metrics in OTLP payloads.");
    }

    private static async Task ReceiveRequestsAsync(HttpListener listener, TaskCompletionSource<CapturedPayload> logs,
        TaskCompletionSource<CapturedPayload> metrics, TaskCompletionSource<CapturedPayload> traces,
        CancellationToken cancellationToken, ConcurrentQueue<CapturedPayload>? capturedLogs = null,
        ConcurrentQueue<CapturedPayload>? capturedMetrics = null,
        ConcurrentQueue<CapturedPayload>? capturedTraces = null)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().WaitAsync(cancellationToken);
                await CaptureAsync(context, logs, metrics, traces, capturedLogs, capturedMetrics, capturedTraces);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static async Task CaptureAsync(HttpListenerContext context, TaskCompletionSource<CapturedPayload> logs,
        TaskCompletionSource<CapturedPayload> metrics, TaskCompletionSource<CapturedPayload> traces,
        ConcurrentQueue<CapturedPayload>? capturedLogs, ConcurrentQueue<CapturedPayload>? capturedMetrics,
        ConcurrentQueue<CapturedPayload>? capturedTraces)
    {
        var path = context.Request.Url?.AbsolutePath ?? string.Empty;
        var destination = path.EndsWith("/logs", StringComparison.Ordinal) ? logs
            : path.EndsWith("/metrics", StringComparison.Ordinal) ? metrics
            : path.EndsWith("/traces", StringComparison.Ordinal) ? traces
            : null;
        byte[]? payload = null;

        if (destination is not null)
        {
            await using var buffer = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(buffer);
            payload = buffer.ToArray();
        }

        context.Response.StatusCode = destination is null ? (int)HttpStatusCode.NotFound : (int)HttpStatusCode.OK;
        context.Response.ContentLength64 = 0;
        context.Response.Close();
        if (destination is not null && payload is not null)
        {
            var capturedPayload = new CapturedPayload(payload, path,
                context.Request.Headers[HttpRequestHeader.Authorization.ToString()]);
            var capturedPayloads = destination == logs ? capturedLogs
                : destination == metrics ? capturedMetrics
                : capturedTraces;
            capturedPayloads?.Enqueue(capturedPayload);

            destination.TrySetResult(capturedPayload);
        }
    }

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void AssertContains(byte[] payload, string expected, string description)
    {
        var decodedPayload = Encoding.UTF8.GetString(payload);
        if (!decodedPayload.Contains(expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The exported {description} did not contain '{expected}'.");
        }
    }

    private static void AssertEqual(string? actual, string expected, string description)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The {description} was '{actual}', expected '{expected}'.");
        }
    }

    private static async Task StopServiceAsync(Process service)
    {
        using var signal = Process.Start(new ProcessStartInfo("kill", $"-TERM {service.Id}")
        {
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Could not send the shutdown signal to the service.");
        await signal.WaitForExitAsync();
        if (signal.ExitCode != 0)
        {
            throw new InvalidOperationException("Could not send the shutdown signal to the service.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.WaitForExitAsync(timeout.Token);
        if (service.ExitCode != 0)
        {
            throw new InvalidOperationException($"Service shutdown failed (exit code {service.ExitCode}).");
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PlaygroundDotnetOtel.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the solution root from the integration test output directory.");
    }

    private sealed record CapturedPayload(byte[] Payload, string Path, string? Authorization);
}