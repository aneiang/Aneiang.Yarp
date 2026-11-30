using System.Collections.Concurrent;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Infrastructure.Deployment;
using Aneiang.Yarp.Dashboard.Infrastructure.HostedServices;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Infrastructure.Plugin;
using Aneiang.Yarp.Dashboard.Infrastructure.Policies;
using Aneiang.Yarp.Dashboard.Infrastructure.Realtime;
using Aneiang.Yarp.Dashboard.Infrastructure.Security;
using Aneiang.Yarp.Dashboard.Infrastructure.State;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Services;
using Aneiang.Yarp.Dashboard.Modules.Environments;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Infrastructure.Performance;
using Aneiang.Yarp.Infrastructure.Resilience;
using Aneiang.Yarp.Infrastructure.State;
using Aneiang.Yarp.Models;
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
using Aneiang.Yarp.Validation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IO;
using Yarp.ReverseProxy.Transforms.Builder;

namespace Aneiang.Yarp.Dashboard.Extensions;

/// <summary>Aneiang.Yarp.Dashboard service registration extensions.</summary>
public static partial class DashboardServiceCollectionExtensions
{
    private static IServiceCollection AddDashboardNotificationAndPlugins(
        this IServiceCollection services
    )
    {
        // Notification module removed in Phase 6 cleanup.

        services.AddSingleton<IGatewayPlugin, CircuitBreakerPlugin>();
        services.AddSingleton<IGatewayPlugin, RequestRetryPlugin>();
        services.AddSingleton<IGatewayPlugin, RateLimitPlugin>();
        services.AddSingleton<IGatewayPlugin, WafPlugin>();
        services.AddSingleton<IGatewayPlugin, ProxyLogPlugin>();
        services.AddSingleton<IGatewayPlugin, ResponseCachePlugin>();
        services.AddSingleton<IGatewayPlugin, TrafficMetricsPlugin>();
        services.AddSingleton<IGatewayPlugin, ClusterMetricsPlugin>();
        services.AddSingleton<IGatewayPlugin, HttpServiceDiscoveryPlugin>();
        services.AddSingleton<IGatewayPlugin, CompressionPlugin>();
        services.AddSingleton<IGatewayPlugin, FaultInjectionPlugin>();
        services.AddSingleton<PluginMetricStore>();
        services.AddSingleton<ExternalGatewayPluginHost>();
        services.AddSingleton<GatewayPluginManager>();
        services.AddSingleton<IGatewayPluginManager>(provider =>
            provider.GetRequiredService<GatewayPluginManager>()
        );
        services.AddSingleton<IPluginDashboardBuilder, PluginDashboardBuilder>();
        services.AddSingleton<PluginDashboardInitializer>();
        services.AddSingleton<IPluginRuntimeDomainManager, PluginRuntimeDomainManager>();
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
        services.AddSingleton<IPluginConfigurationMigrator, CircuitBreakerConfigMigrator>();
        services.AddSingleton<IPluginConfigurationMigrator, RetryConfigMigrator>();
        services.AddSingleton<IPluginConfigurationMigrator, WafConfigMigrator>();
        services.AddSingleton<IPluginConfigurationMigrator, RateLimitConfigMigrator>();
        services.AddSingleton<IPluginConfigurationMigrator, ProxyLogConfigMigrator>();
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
