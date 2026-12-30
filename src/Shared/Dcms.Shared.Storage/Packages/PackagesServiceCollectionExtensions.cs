using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dcms.Shared.Storage.Packages;

public static class PackagesServiceCollectionExtensions
{
    /// <summary>
    /// The npm registry, its advisories and the archive store. Safe to call twice: the Functions
    /// plugin and its host both do. <paramref name="handler"/> is the host's PublicEgress handler.
    /// </summary>
    public static IServiceCollection AddNpmPackages(this IServiceCollection services, Func<HttpMessageHandler> handler)
    {
        services.TryAddScoped<PackageStore>();
        services.TryAddScoped<PackageSources>();
        services.TryAddSingleton<NpmRegistry>();
        services.TryAddSingleton<NpmAdvisories>();
        services.AddHttpClient(PackageStore.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(handler);
        return services;
    }
}
