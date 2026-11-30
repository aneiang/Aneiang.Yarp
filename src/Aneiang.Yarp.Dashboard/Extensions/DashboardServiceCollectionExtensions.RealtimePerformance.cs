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
    private static IServiceCollection AddDashboardRealtimeAndPerformance(
        this IServiceCollection services
    )
    {
        services.AddSingleton<TrafficBroadcastService>();
        services.AddHostedService<TrafficBroadcastService>();

        services.AddSingleton<OverviewBroadcastService>();
        services.AddHostedService<OverviewBroadcastService>();
        services.AddSingleton<
            Infrastructure.Realtime.IOverviewSnapshotProvider,
            Infrastructure.Realtime.OverviewSnapshotProvider
        >();

        // Webhook notifications (DingTalk / generic endpoints for config-change events).
        // Redirects are not followed: the SSRF guard checks the URL that was configured, and a 302
        // to http://169.254.169.254/ would arrive at the same place without ever being checked.
        services
            .AddHttpClient("webhook")
            .ConfigurePrimaryHttpMessageHandler(() =>
                new HttpClientHandler { AllowAutoRedirect = false }
            );
        services.AddSingleton<Infrastructure.Notifications.WebhookNotificationService>();

        services.AddSingleton<RecyclableMemoryStreamManager>();
        services.AddSingleton<LockFreeStatistics>();
        services.AddSingleton<ITransformProvider, DownstreamCaptureTransformProvider>();

        // Prometheus exposition: recorded in the proxy pipeline, rendered on demand.
        services.AddSingleton<Infrastructure.Observability.GatewayMetricsCollector>();
        services.AddSingleton<Infrastructure.Observability.UpstreamConnectionMonitor>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Infrastructure.Observability.UpstreamConnectionMonitor>()
        );
        services.AddSingleton<Infrastructure.Observability.GatewayMetricsRenderer>();

        // Staged rollouts. The supervisor is the only thing that closes an observation window, and
        // it runs in-process because the metric counters it reads are per-instance — a rollout on
        // three gateway nodes is three rollouts, which is why the docs say so out loud.
        services.AddSingleton<Modules.Canary.Services.CanaryLedgerStore>();
        services.AddSingleton<
            Modules.Canary.Services.ICanaryRolloutService,
            Modules.Canary.Services.CanaryRolloutService
        >();
        services.AddHostedService<Modules.Canary.Services.CanaryRolloutSupervisor>();

        return services;
    }
}
