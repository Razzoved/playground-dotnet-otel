using System.Diagnostics.Metrics;

namespace OtelDemoService;

public class Worker(ILogger<Worker> logger) : BackgroundService
{
    public const string MeterName = "OtelDemoService.Worker";

    private static readonly Meter WorkerMeter = new(MeterName);
    private static readonly Counter<long> IterationCounter = WorkerMeter.CreateCounter<long>("worker.iterations");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Worker running at: {time}", DateTimeOffset.Now);
            }
            IterationCounter.Add(1);
            await Task.Delay(Random.Shared.Next(500, 10000), stoppingToken);
        }
    }
}