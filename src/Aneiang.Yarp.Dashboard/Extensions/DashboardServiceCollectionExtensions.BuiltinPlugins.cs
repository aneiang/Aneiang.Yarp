using Aneiang.Yarp.Dashboard.Infrastructure.Plugin;
using Aneiang.Yarp.Plugin.Cache;
using Aneiang.Yarp.Plugin.CircuitBreaker;
using Aneiang.Yarp.Plugin.Compression;
using Aneiang.Yarp.Plugin.FaultInjection;
using Aneiang.Yarp.Plugin.Metrics;
using Aneiang.Yarp.Plugin.ProxyLog;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Aneiang.Yarp.Plugin.RateLimit;
using Aneiang.Yarp.Plugin.Retry;
using Aneiang.Yarp.Plugin.ServiceDiscovery;
using Aneiang.Yarp.Plugin.Waf;
using Aneiang.Yarp.Plugins;
using Aneiang.Yarp.Plugins.CircuitBreaker.Services;
using Aneiang.Yarp.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Aneiang.Yarp.Dashboard.Extensions;

/// <summary>Aneiang.Yarp.Dashboard service registration extensions.</summary>
public static partial class DashboardServiceCollectionExtensions
{
    /// <summary>
    /// Registers the eleven first-party plugins and their runtime host services.
    /// External plugins are discovered separately by <see cref="ExternalGatewayPluginHost"/>.
    /// </summary>
    private static IServiceCollection AddDashboardBuiltinPlugins(this IServiceCollection services)
    {
        services.AddGatewayPlugin<CircuitBreakerPlugin>();
        services.AddGatewayPlugin<RequestRetryPlugin>();
        services.AddGatewayPlugin<RateLimitPlugin>();
        services.AddGatewayPlugin<WafPlugin>();
        services.AddGatewayPlugin<ProxyLogPlugin>();
        services.AddGatewayPlugin<ResponseCachePlugin>();
        services.AddGatewayPlugin<TrafficMetricsPlugin>();
        services.AddGatewayPlugin<ClusterMetricsPlugin>();
        services.AddGatewayPlugin<HttpServiceDiscoveryPlugin>();
        services.AddGatewayPlugin<CompressionPlugin>();
        services.AddGatewayPlugin<FaultInjectionPlugin>();
        services.AddSingleton<PluginMetricStore>();
        services.AddSingleton<ExternalGatewayPluginHost>();
        services.AddSingleton<GatewayPluginManager>();
        services.AddSingleton<IGatewayPluginManager>(provider =>
            provider.GetRequiredService<GatewayPluginManager>()
        );
        services.AddSingleton<IPluginDashboardBuilder, PluginDashboardBuilder>();
        services.AddSingleton<PluginDashboardInitializer>();
        services.AddSingleton<IPluginRuntimeDomainManager, PluginRuntimeDomainManager>();
        services.AddSingleton<PluginBindingPublishGate>();
        services.AddSingleton<IPluginBindingMutationService, PluginBindingMutationService>();
        services.AddSingleton(provider =>
            (PluginRuntimeDomainManager)provider.GetRequiredService<IPluginRuntimeDomainManager>()
        );
        services.AddHostedService<PluginRuntimeDomainInitializer>();
        services.AddSingleton<IPluginActivationState>(provider =>
            provider.GetRequiredService<GatewayPluginManager>()
        );
        services.AddSingleton<GatewayPluginExecutionPlanProvider>();
        services.AddSingleton<IPluginManifestCatalog>(provider =>
            provider.GetRequiredService<IGatewayPluginManager>()
        );
        services.AddSingleton<
            IPluginConfigurationSchemaValidator,
            PluginConfigurationSchemaValidator
        >();
        services.AddSingleton<
            IPluginConfigurationMigrationService,
            PluginConfigurationMigrationService
        >();
        services.AddSingleton<
            IPluginConfigurationMigrator,
            Aneiang.Yarp.Plugins.CircuitBreaker.CircuitBreakerConfigMigrator
        >();
        services.AddSingleton<
            IPluginConfigurationMigrator,
            Aneiang.Yarp.Plugins.Retry.RetryConfigMigrator
        >();
        services.AddSingleton<
            IPluginConfigurationMigrator,
            Aneiang.Yarp.Plugins.Waf.WafConfigMigrator
        >();
        services.AddSingleton<
            IPluginConfigurationMigrator,
            Aneiang.Yarp.Plugins.RateLimit.RateLimitConfigMigrator
        >();
        services.AddSingleton<
            IPluginConfigurationMigrator,
            Aneiang.Yarp.Plugins.ProxyLog.ProxyLogConfigMigrator
        >();
        services.AddSingleton<CircuitBreakerWarmupService>();
        services.AddSingleton<IPluginRuntimeResource>(provider =>
            provider.GetRequiredService<CircuitBreakerWarmupService>()
        );
        services.AddSingleton<IPluginRuntimeResource, ServiceDiscoveryRefreshService>();
        services.AddHttpClient("service-discovery");
        services.AddSingleton<PluginResourceLifecycleCoordinator>();
        services.AddSingleton<IPluginResourceLifecycleCoordinator>(provider =>
            provider.GetRequiredService<PluginResourceLifecycleCoordinator>()
        );
        services.AddHostedService(provider =>
            provider.GetRequiredService<PluginResourceLifecycleCoordinator>()
        );
        services.AddSingleton<PluginResourceMonitor>();
        services.AddSingleton<IPluginResourceMonitor>(provider =>
            provider.GetRequiredService<PluginResourceMonitor>()
        );

        return services;
    }
}
