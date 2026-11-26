using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OtelDemoService;

var builder = Host.CreateDefaultBuilder(args);

builder.UseWindowsService();
builder.ConfigureServices((context, services) =>
{
    services.AddOtelTelemetry(context.Configuration);
    services.AddHostedService<Worker>();
});
builder.ConfigureWebHost(webBuilder =>
{
    webBuilder.UseKestrel();
    webBuilder.ConfigureKestrel((context, options) => options.Configure(context.Configuration.GetSection("Kestrel")));
    webBuilder.ConfigureServices(services => services.AddRouting());
    webBuilder.Configure(app =>
    {
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapFibonacciEndpoint());
    });
});

using var host = builder.Build();
host.Run();