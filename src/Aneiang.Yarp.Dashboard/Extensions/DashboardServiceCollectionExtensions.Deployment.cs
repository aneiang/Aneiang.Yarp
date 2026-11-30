using Aneiang.Yarp.Dashboard.Infrastructure.Deployment;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Dashboard.Extensions;

public static partial class DashboardServiceCollectionExtensions
{
    /// <summary>
    /// Registers deployment services: endpoint role resolution, config validation, snapshot store and
    /// hot-reload. Call as <c>services.AddAneiangYarpDeployment()</c>; settings come from DI.
    /// </summary>
    public static IServiceCollection AddAneiangYarpDeployment(this IServiceCollection services)
    {
        services.AddOptions<DeploymentOptions>().BindConfiguration(DeploymentOptions.SectionName);

        services.TryAddSingleton<DeploymentRestartState>();
        services.TryAddSingleton<EndpointRoleResolver>(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var options = sp.GetRequiredService<IOptions<DeploymentOptions>>().Value;
            options.ResolvedEndpoints.Clear();
            return new EndpointRoleResolver(configuration, options);
        });

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, DeploymentConfigValidator>()
        );
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<
                IHostedService,
                Infrastructure.HostedServices.KestrelEndpointChangeDetector
            >()
        );
        return services;
    }
}
