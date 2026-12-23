using argus.Server.OperationalHealth;

namespace argus.Server.Http;

internal static class OperationalHealthCollectorEndpoints
{
    public static void Map(IEndpointRouteBuilder app, OperationalHealthCollector collector)
    {
        app.MapPost("/internal/operational-health/starts", collector.StartAsync);
        app.MapPost("/internal/operational-health/batches", collector.BatchAsync);
    }
}
