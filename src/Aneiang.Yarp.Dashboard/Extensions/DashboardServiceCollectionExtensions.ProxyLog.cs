using System.Collections.Concurrent;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Infrastructure.Deployment;
using Aneiang.Yarp.Dashboard.Infrastructure.Export;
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
    private static IServiceCollection AddDashboardProxyLog(this IServiceCollection services)
    {
        // Register ProxyLogPluginOptions mapped from DashboardOptions.ProxyLog
        services.AddSingleton<IConfigureOptions<ProxyLogPluginOptions>>(sp =>
        {
            return new ConfigureNamedOptions<ProxyLogPluginOptions>(
                Options.DefaultName,
                pluginOpts =>
                {
                    var dashboardOpts = sp.GetRequiredService<IOptions<DashboardOptions>>().Value;
                    var logOpts = dashboardOpts.ProxyLog;
                    pluginOpts.LogPersistenceEnabled = logOpts.LogPersistenceEnabled;
                    pluginOpts.LogMetaRetentionDays = logOpts.LogMetaRetentionDays;
                    pluginOpts.LogBodyRetentionDays = logOpts.LogBodyRetentionDays;
                    pluginOpts.EnableProxyRequestBodyCapture =
                        logOpts.EnableProxyRequestBodyCapture;
                    pluginOpts.EnableProxyResponseBodyCapture =
                        logOpts.EnableProxyResponseBodyCapture;
                    pluginOpts.LogMaxBodyLength = logOpts.LogMaxBodyLength;
                    pluginOpts.LogMaxBodyBufferBytes = logOpts.LogMaxBodyBufferBytes;
                    pluginOpts.EnableLogSampling = logOpts.EnableLogSampling;
                    pluginOpts.LogSamplingRate = logOpts.LogSamplingRate;
                    pluginOpts.LogErrorsOnly = logOpts.LogErrorsOnly;
                    pluginOpts.MinLogLevel = logOpts.MinLogLevel;
                    pluginOpts.LogBufferCapacity = logOpts.LogBufferCapacity;
                    pluginOpts.LogHeaderBlacklist = logOpts.LogHeaderBlacklist ?? [];
                    pluginOpts.LogQueryBlacklist = logOpts.LogQueryBlacklist ?? [];
                    pluginOpts.LogJsonFieldSanitizeList = logOpts.LogJsonFieldSanitizeList ?? [];
                }
            );
        });

        services.TryAddSingleton<ProxyLogRuntimeSettings>();
        services.AddSingleton<LogSettingsService>();
        services.AddHostedService(sp => sp.GetRequiredService<LogSettingsService>());
        services.AddSingleton<IProxyLogStore>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<DashboardOptions>>().Value;
            var runtimeSettings = sp.GetRequiredService<ProxyLogRuntimeSettings>();
            return new ProxyLogStore(
                opts.ProxyLog.LogBufferCapacity,
                persistenceEnabled: opts.ProxyLog.LogPersistenceEnabled,
                runtimeSettings: runtimeSettings
            );
        });
        services.AddSingleton<ProxyLogStore>(sp =>
            (ProxyLogStore)sp.GetRequiredService<IProxyLogStore>()
        );
        services.AddSingleton<LogSanitizer>();
        services.AddSingleton<ILogSanitizer>(sp => sp.GetRequiredService<LogSanitizer>());

        // Log sampling + filtering (extracted from YarpRequestCaptureMiddleware)
        services.AddSingleton<ILogSampler, LogSampler>();
        services.AddSingleton<ILogFilter, LogFilter>();
        services.AddSingleton<IProxyLogCapture, ProxyLogCapture>();

        // SqliteProxyLogWriter: converts LogEntry → Entity and delegates to IProxyLogRepository
        services.AddSingleton<SqliteProxyLogWriter>();
        // AsyncLogPersistenceService: background service that reads from Channel and writes batches to SQLite
        services.AddSingleton<AsyncLogPersistenceService>();
        services.AddSingleton<IProxyLogPersistenceService>(sp =>
            sp.GetRequiredService<AsyncLogPersistenceService>()
        );
        services.AddSingleton<IPluginRuntimeResource>(sp =>
            sp.GetRequiredService<AsyncLogPersistenceService>()
        );

        // D3: pluggable export sinks. Adding a format is a one-line registration here.
        services.AddSingleton<ILogExportSink, CsvLogExportSink>();
        services.AddSingleton<ILogExportSink, JsonLogExportSink>();
        services.AddSingleton<ILogExportService, LogExportService>();

        return services;
    }
}
