using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace OtelDemoService;

public static class FibonacciEndpoint
{
    public static IEndpointRouteBuilder MapFibonacciEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/foo", Handle);
        return endpoints;
    }

    private static IResult Handle(ILogger<Worker> logger)
    {
        var sequenceId = Guid.NewGuid().ToString("D");
        var length = Random.Shared.Next(1, 33);
        long previous = 0;
        long current = 1;
        long finalValue = 0;

        using (logger.BeginScope(new Dictionary<string, object> { ["SequenceId"] = sequenceId }))
        {
            for (var index = 0; index < length; index++)
            {
                finalValue = index switch
                {
                    0 => 0,
                    1 => 1,
                    _ => previous + current
                };

                if (index >= 2)
                {
                    previous = current;
                    current = finalValue;
                }

                logger.LogInformation("Fibonacci step {Step}: {Value}", index + 1, finalValue);
            }
        }

        return Results.Ok(finalValue);
    }
}