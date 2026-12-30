using NeoOnEdge.Api.Services;
using NeoOnEdge.Api.Services.Routing;

namespace NeoOnEdge.Api.Extensions;

internal static class ServiceCollectionQuoteExtensions
{
    public static IServiceCollection AddNeoRouteQuoteServices(this IServiceCollection services)
    {
        services.AddSingleton<WaxRpc>();
        services.AddSingleton<ChainPoolSource>();
        services.AddHostedService(provider => provider.GetRequiredService<ChainPoolSource>());
        services.AddSingleton<RouteVerifier>();
        services.AddSingleton<RouteEngine>();
        services.AddSingleton<NeoRouteQuoteService>();
        return services;
    }
}
