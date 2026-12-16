using argus.Server.OperationalHealth;

namespace argus.Server.Http;

internal static class OperationalHealthRouteMapping
{
    internal static RouteHandlerBuilder Observe(this RouteHandlerBuilder endpoint, string operation) =>
        endpoint.WithMetadata(new OperationalRoute(operation));
}
