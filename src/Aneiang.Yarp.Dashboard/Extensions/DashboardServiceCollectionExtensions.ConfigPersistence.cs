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
    private static IServiceCollection AddDashboardConfigPersistence(
        this IServiceCollection services
    )
    {
        services.AddSingleton<ConfigPersistenceService>();
        services.AddSingleton<IConfigPersistenceService>(sp =>
            sp.GetRequiredService<ConfigPersistenceService>()
        );
        services.AddSingleton<IConfigDiffService, ConfigDiffService>();

        // Cross-environment comparison and promotion. Registration is unconditional; the endpoints
        // refuse with a clear message when only one environment is configured.
        services.AddSingleton<EnvironmentDiffService>();
        services.AddSingleton<EnvironmentPromotionService>();
        services.AddSingleton<IEnvironmentReloader, EnvironmentReloader>();
        services.AddSingleton<IPromotionAudit, PromotionAudit>();

        services.AddSingleton<ConfigSnapshotScheduler>();
        services.AddSingleton<IConfigSnapshotScheduler>(sp =>
            sp.GetRequiredService<ConfigSnapshotScheduler>()
        );
        services.AddHostedService(sp => sp.GetRequiredService<ConfigSnapshotScheduler>());
        services.AddSingleton<IGatewayIdentityService, GatewayIdentityService>();

        // Pre-flight checks: validate-before-save + whole-config integrity.
        services.AddSingleton<IConfigurationValidator, ConfigurationValidator>();
        services.AddSingleton<ConfigPlanService>();

        // Swap the core library's permissive guard for the real validator, so every write path
        // — dashboard forms, client self-registration, batch import, history rollback, AI tools —
        // goes through the same checks. Replace (not Add) because the core registered a default.
        services.Replace(
            ServiceDescriptor.Singleton<IConfigurationGuard, ConfigurationValidatorGuard>()
        );

        return services;
    }
}
