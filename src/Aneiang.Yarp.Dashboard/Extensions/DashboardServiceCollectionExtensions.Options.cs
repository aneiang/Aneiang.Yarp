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
    private static IServiceCollection AddDashboardOptions(
        this IServiceCollection services,
        Action<DashboardOptions>? configureOptions
    )
    {
        services
            .AddOptions<DashboardOptions>()
            .BindConfiguration(DashboardOptions.SectionName)
            .Configure<IConfiguration>(
                (options, config) =>
                {
                    var controlPlane = config
                        .GetSection(ControlPlaneSecurityOptions.SectionName)
                        .Get<ControlPlaneSecurityOptions>();
                    if (controlPlane == null || string.IsNullOrWhiteSpace(controlPlane.AuthMode))
                        return;

                    // Explicit Dashboard auth config still wins. Unified control-plane config fills only when Dashboard auth is None.
                    if (
                        options.Auth.AuthMode != DashboardAuthMode.None
                        || options.Auth.AuthorizeRequest != null
                    )
                        return;

                    if (
                        string.Equals(
                            controlPlane.AuthMode,
                            "ApiKey",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        options.Auth.AuthMode = DashboardAuthMode.ApiKey;
                        options.Auth.ApiKey = controlPlane.ApiKey;
                        options.Auth.ApiKeyHeaderName = string.IsNullOrWhiteSpace(
                            controlPlane.ApiKeyHeaderName
                        )
                            ? "X-Api-Key"
                            : controlPlane.ApiKeyHeaderName;
                    }
                    else if (
                        string.Equals(
                            controlPlane.AuthMode,
                            "CustomJwt",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        options.Auth.AuthMode = DashboardAuthMode.CustomJwt;
                        options.Auth.JwtUsername = controlPlane.Username ?? "admin";
                        options.Auth.JwtPassword = controlPlane.Password;
                    }
                    else if (
                        string.Equals(
                            controlPlane.AuthMode,
                            "DefaultJwt",
                            StringComparison.OrdinalIgnoreCase
                        )
                        || string.Equals(
                            controlPlane.AuthMode,
                            "BasicAuth",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        options.Auth.AuthMode = DashboardAuthMode.DefaultJwt;
                        options.Auth.JwtPassword = controlPlane.Password;
                    }
                }
            );

        // Sub-options: Auth and ProxyLog can be injected independently
        services.AddOptions<DashboardAuthOptions>().BindConfiguration("Gateway:Dashboard:Auth");
        services.AddOptions<ProxyLogOptions>().BindConfiguration("Gateway:Dashboard:ProxyLog");

        services
            .AddOptions<ConfigHistoryOptions>()
            .BindConfiguration(ConfigHistoryOptions.SectionName)
            .PostConfigure(options =>
            {
                options.MaxSnapshots = Math.Max(1, options.MaxSnapshots);
                options.SnapshotQueueCapacity = Math.Max(1, options.SnapshotQueueCapacity);
            });

        // Deployment options — BindConfiguration provides raw config; AddAneiangYarpDeployment
        // (if called) will PostConfigure to normalize Mode (Auto→Split/AllInOne).
        services.AddOptions<DeploymentOptions>().BindConfiguration(DeploymentOptions.SectionName);

        // AI assistant options — binds from top-level "AI" section
        services.AddOptions<AIOptions>().BindConfiguration(AIOptions.SectionName);

        // Canary rollout defaults. Binds the documented section, then clamps so a typo in appsettings
        // cannot produce a rollout that never evaluates (window 0) or never trips (threshold 0).
        services
            .AddOptions<Modules.Canary.Models.CanaryOptions>()
            .BindConfiguration(Modules.Canary.Models.CanaryOptions.SectionName)
            .PostConfigure(options =>
            {
                options.ObservationWindowSeconds = Math.Clamp(
                    options.ObservationWindowSeconds,
                    10,
                    7200
                );
                options.TickSeconds = Math.Clamp(options.TickSeconds, 1, 60);
                options.MaxWindowExtensions = Math.Clamp(options.MaxWindowExtensions, 0, 20);
                options.MinSamples = Math.Clamp(options.MinSamples, 1, 1_000_000);
                options.MaxRetainedRollouts = Math.Clamp(options.MaxRetainedRollouts, 1, 500);
                if (options.ErrorRateThreshold is <= 0 or > 1)
                    options.ErrorRateThreshold = 0.2;
                if (options.DefaultSteps is not { Length: > 0 })
                    options.DefaultSteps = new[] { 10, 30, 50, 100 };
            });

        // Metric alert thresholds. Clamped for the same reason as the canary options: a window of 0
        // or a threshold of 0 produces a rule that either never evaluates or fires on everything.
        services
            .AddOptions<Modules.Alerting.Models.MetricAlertOptions>()
            .BindConfiguration(Modules.Alerting.Models.MetricAlertOptions.SectionName)
            .PostConfigure(options =>
            {
                options.TickSeconds = Math.Clamp(options.TickSeconds, 5, 300);
                options.MaxIncidents = Math.Clamp(options.MaxIncidents, 10, 5000);
                options.DefaultWindowSeconds = Math.Clamp(options.DefaultWindowSeconds, 10, 3600);
                options.DefaultForSeconds = Math.Clamp(options.DefaultForSeconds, 0, 3600);
                options.DefaultMinSamples = Math.Clamp(options.DefaultMinSamples, 1, 1_000_000);
                if (options.DefaultErrorRateThreshold is <= 0 or > 1)
                    options.DefaultErrorRateThreshold = 0.05;
                if (options.DefaultLatencyP99Seconds is <= 0 or > 3600)
                    options.DefaultLatencyP99Seconds = 1.0;
            });

        services.AddSingleton<Modules.Alerting.Services.AlertNoiseReductionService>();
        services.AddSingleton<Modules.Alerting.Services.AlertDigestSupervisor>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Modules.Alerting.Services.AlertDigestSupervisor>()
        );
        services.AddSingleton<Modules.Alerting.Services.MetricAlertStore>();
        services.AddSingleton<
            Modules.Alerting.Services.IMetricAlertService,
            Modules.Alerting.Services.MetricAlertService
        >();
        services.AddHostedService<Modules.Alerting.Services.MetricAlertSupervisor>();

        // Alert pipeline: gateway alerts flow into the notification dispatcher,
        // which fans out to subscribed webhook platforms with cooldown + retry.
        // Auto-mitigation: deterministic local detection -> safe action -> verify -> restore.
        services.AddSingleton<Modules.Monitoring.Services.AutoMitigationService>();
        services.AddSingleton<Modules.Monitoring.Services.MitigationExecutor>();
        services.AddHostedService<Modules.Monitoring.Services.AutoMitigationSupervisor>();

        services.AddSingleton<Infrastructure.Notifications.NotificationDispatcher>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Infrastructure.Notifications.NotificationDispatcher>()
        );
        services.AddSingleton<Infrastructure.Notifications.WebhookAlertService>();
        services.AddSingleton<
            Aneiang.Yarp.Dashboard.Infrastructure.Alert.IGatewayAlertService,
            Aneiang.Yarp.Dashboard.Infrastructure.Notifications.WebhookAlertService
        >();

        if (configureOptions != null)
            services.Configure(configureOptions);

        return services;
    }
}
