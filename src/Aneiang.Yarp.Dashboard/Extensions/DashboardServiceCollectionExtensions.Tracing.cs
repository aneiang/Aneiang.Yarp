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
    private static IServiceCollection AddDashboardTracing(this IServiceCollection services)
    {
        // Off by default: when disabled no tracer provider and no exporter are created at all, so
        // there is nothing trying to reach a collector nobody configured.
        services
            .AddOptions<Modules.Tracing.Models.GatewayTracingOptions>()
            .BindConfiguration(Modules.Tracing.Models.GatewayTracingOptions.SectionName)
            .PostConfigure(options =>
            {
                options.RecentTraceCapacity = Math.Clamp(options.RecentTraceCapacity, 1, 1000);
                options.MaxSpansPerTrace = Math.Clamp(options.MaxSpansPerTrace, 4, 500);

                // A ratio outside 0..1 means "sample nothing" or "sample everything" depending on
                // which side the comparison falls; NaN means neither. All three are typos.
                if (double.IsNaN(options.SamplingRatio) || options.SamplingRatio is < 0 or > 1)
                    options.SamplingRatio = 0.1;

                if (string.IsNullOrWhiteSpace(options.ServiceName))
                    options.ServiceName = "aneiang-gateway";
                if (string.IsNullOrWhiteSpace(options.Protocol))
                    options.Protocol = "grpc";
            });

        services.AddSingleton(sp =>
            sp.GetRequiredService<IOptions<Modules.Tracing.Models.GatewayTracingOptions>>().Value
        );

        // The buffer size comes from options, so it cannot be a plain AddSingleton<T>().
        services.AddSingleton(sp =>
        {
            var tracing = sp.GetRequiredService<
                IOptions<Modules.Tracing.Models.GatewayTracingOptions>
            >().Value;
            return new Modules.Tracing.Services.TraceRingBuffer(
                Modules.Tracing.Services.GatewayTracingHost.BufferSources,
                tracing.RecentTraceCapacity,
                tracing.MaxSpansPerTrace
            );
        });

        services.AddSingleton(sp => new Modules.Tracing.Services.RuntimeRatioSampler(
            sp.GetRequiredService<
                IOptions<Modules.Tracing.Models.GatewayTracingOptions>
            >().Value.SamplingRatio
        ));

        // Owns the panel-written credential file. Registered before the host so the host can merge
        // the panel's headers into what it hands the exporter.
        services.AddSingleton(sp => new Modules.Tracing.Services.TracingAuthStore(
            sp.GetRequiredService<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>().ContentRootPath,
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Modules.Tracing.Services.TracingAuthStore>>()
        ));

        // Registered twice on purpose: the hosted service starts the provider, and the tracing API
        // reads IsRunning / StartError off the same instance.
        services.AddSingleton<Modules.Tracing.Services.GatewayTracingHost>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Modules.Tracing.Services.GatewayTracingHost>()
        );
        services.AddSingleton<
            Modules.Tracing.Services.IGatewayTracingService,
            Modules.Tracing.Services.GatewayTracingService
        >();

        // Null path: named client with only the probe's own linked timeout. Registered separately
        // from the other named clients so a future change to their handlers cannot alter what the
        // probe measures.
        services.AddHttpClient(Modules.Tracing.Services.TracingExportProbe.HttpClientName);
        services.AddSingleton<Modules.Tracing.Services.TracingExportProbe>();

        return services;
    }
}
