using Aneiang.Yarp.Controllers;
using Aneiang.Yarp.Infrastructure.Security;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Services.ProxyConfigHealth;
using Aneiang.Yarp.Validation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.LoadBalancing;

namespace Aneiang.Yarp.Extensions;

/// <summary>
/// Aneiang.Yarp service registration extensions.
/// </summary>
public static class AneiangYarpServiceCollectionExtensions
{
    // -- Gateway

    /// <summary>
    /// Register the YARP gateway with full pipeline support.
    /// Automatically loads routes/clusters from <c>ReverseProxy</c> config section and enables dynamic config updates.
    /// </summary>
    /// <param name="services">IServiceCollection</param>
    /// <param name="configureReverseProxy">Optional YARP pipeline customization (transforms, service discovery, etc.).</param>
    /// <param name="enableRegistration">
    /// Whether to expose the route registration API (<c>GatewayConfigController</c>).
    /// Set to <c>false</c> when this gateway should not accept external route registration requests.
    /// Default: <c>true</c>.
    /// </param>
    public static IServiceCollection AddAneiangYarp(
        this IServiceCollection services,
        Action<IReverseProxyBuilder>? configureReverseProxy = null,
        bool enableRegistration = true
    )
    {
        // Guard: prevent double registration
        if (services.Any(sd => sd.ServiceType == typeof(AneiangProxyConfigProvider)))
        {
            return services;
        }

        services.AddGatewayApiAuth();
        services.TryAddSingleton(
            new GatewayControlPlaneOptions { EnableRegistration = enableRegistration }
        );
        services.TryAddSingleton<GatewayApiAuthFilter>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<
                IConfigureOptions<MvcOptions>,
                GatewayApiAuthMvcOptionsSetup
            >()
        );
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, GatewayControlPlaneSecurityValidator>()
        );

        // Trusted-proxy support: installed as a startup filter so it always runs before WAF, rate
        // limiting and audit logging, and so it is opt-in through configuration rather than an
        // app.Use... call every host has to remember. Empty configuration installs nothing.
        services
            .AddOptions<TrustedProxyOptions>()
            .BindConfiguration(TrustedProxyOptions.SectionName);
        services.TryAddEnumerable(
            ServiceDescriptor.Transient<IStartupFilter, ForwardedHeadersStartupFilter>()
        );

        var proxyBuilder = services.AddReverseProxy();

        // Route-level Timeout / TimeoutPolicy are enforced by the ASP.NET Core request
        // timeouts middleware. Without these services YARP logs "TimeoutNotApplied" and
        // lets the request run to completion — the configuration silently does nothing.
        services.AddRequestTimeouts();

        // Enable YARP active health checks (periodic probing of backend destinations)
        // YARP registers IActiveHealthCheckMonitor internally; just need health check services
        services.AddHealthChecks();

        // Register custom load balancing policies
        services.AddSingleton<ILoadBalancingPolicy, IpBasedLoadBalancingPolicy>();
        // Smooth weighted round-robin, the policy behind canary rollouts. Registered unconditionally:
        // it is inert until a cluster selects it by name.
        services.AddSingleton<ILoadBalancingPolicy, WeightedLoadBalancingPolicy>();

        configureReverseProxy?.Invoke(proxyBuilder);

        // AneiangProxyConfigProvider: single source of truth (static config from IConfiguration +
        // dynamic config loaded later by DynamicYarpConfigService). Replaces InMemoryConfigProvider.
        services.AddSingleton<AneiangProxyConfigProvider>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var section = config.GetSection("ReverseProxy");
            return new AneiangProxyConfigProvider(
                YarpConfigParser.ParseRoutes(section.GetSection("Routes")),
                YarpConfigParser.ParseClusters(section.GetSection("Clusters"))
            );
        });

        // Sole config provider - both static + dynamic
        services.AddSingleton<IProxyConfigProvider>(sp =>
            sp.GetRequiredService<AneiangProxyConfigProvider>()
        );

        // Environment registry: keeps "what we serve" apart from "what we edit". Registered as the
        // concrete type as well, because the control plane needs to expose the full list.
        // AddOptions is idempotent, so this is safe even when AddAneiangStorage already bound it.
        services
            .AddOptions<Aneiang.Yarp.Storage.StorageOptions>()
            .BindConfiguration(Aneiang.Yarp.Storage.StorageOptions.SectionName);
        services.AddSingleton<GatewayEnvironments.GatewayEnvironmentRegistry>();
        services.AddSingleton<Aneiang.Yarp.Storage.IStorageEnvironmentResolver>(sp =>
            sp.GetRequiredService<GatewayEnvironments.GatewayEnvironmentRegistry>()
        );

        // Dynamic config service (depends on IRouteRepository, IClusterRepository and IConfigChangeAuditLog
        // which are registered by Dashboard when AddAneiangYarpDashboard is called)
        services.AddSingleton<DynamicYarpConfigService>();
        services.AddSingleton<IDynamicYarpConfigService>(sp =>
            sp.GetRequiredService<DynamicYarpConfigService>()
        );

        // Cross-environment reads and replace-writes for diff and promotion. Kept off the dynamic
        // config service on purpose: it must not touch the in-memory working set, which belongs to
        // whichever environment the control plane is editing.
        services.TryAddSingleton<IEnvironmentConfigStore, EnvironmentConfigStore>();

        // Pre-flight guard for configuration writes. Permissive by default: a host that uses the
        // core library alone keeps its historical "accept what you are given" behaviour. The
        // dashboard calls Replace(...) later to plug in the real validator, which is what makes
        // self-registration / import / rollback go through the same checks as the UI forms.
        services.TryAddSingleton<IConfigurationGuard, PermissiveConfigurationGuard>();
        services.AddSingleton<IGatewaySnapshotCompiler, GatewaySnapshotCompiler>();
        services.AddSingleton<IGatewaySnapshotPublisher, GatewaySnapshotPublisher>();

        // Proxy config apply-error capture: singleton store + YARP IConfigChangeListener.
        // YARP collects all IConfigChangeListener registrations via IEnumerable<T>, so
        // registering this singleton is enough to receive reload failure callbacks.
        services.AddSingleton<IProxyConfigErrorStore, ProxyConfigErrorStore>();
        services.AddSingleton<IConfigChangeListener, YarpConfigErrorListener>();

        // Built-in transform options
        services
            .AddOptions<BuiltinTransformOptions>()
            .BindConfiguration(BuiltinTransformOptions.SectionName);

        // Register controllers + views so this library's controllers/MVC are discoverable
        services
            .AddControllersWithViews()
            .AddApplicationPart(typeof(GatewayConfigController).Assembly);

        // gRPC registry endpoint is opt-in: call AddAneiangYarpGrpcServer() + MapAneiangYarpGrpc().
        // Keeping it out of AddAneiangYarp avoids forcing the gRPC server stack onto hosts that
        // only use REST registration.

        // Remove registration API endpoints when disabled (security: no route = 404, not 401/403)
        if (!enableRegistration)
        {
            services.AddSingleton<
                IConfigureOptions<MvcOptions>,
                DisableRegistrationApiMvcOptionsSetup
            >();
        }

        return services;
    }

    // -- Gateway API authorization

    /// <summary>
    /// Enable authorization for the gateway config API (register-route, delete-route, etc.).
    /// Supports BasicAuth and ApiKey modes.
    /// </summary>
    public static IServiceCollection AddGatewayApiAuth(
        this IServiceCollection services,
        Action<GatewayApiAuthOptions>? configureOptions = null
    )
    {
        services
            .AddOptions<ControlPlaneSecurityOptions>()
            .BindConfiguration(ControlPlaneSecurityOptions.SectionName);

        services
            .AddOptions<GatewayApiAuthOptions>()
            .Configure<IConfiguration>(
                (options, config) =>
                {
                    // 1. Unified control-plane security config
                    var controlPlane = config
                        .GetSection(ControlPlaneSecurityOptions.SectionName)
                        .Get<ControlPlaneSecurityOptions>();
                    if (controlPlane != null && !string.IsNullOrWhiteSpace(controlPlane.AuthMode))
                    {
                        if (
                            Enum.TryParse<GatewayApiAuthMode>(
                                controlPlane.AuthMode,
                                ignoreCase: true,
                                out var mode
                            )
                        )
                        {
                            options.Mode = mode;
                            options.Username = controlPlane.Username;
                            options.Password = controlPlane.Password;
                            options.ApiKey = controlPlane.ApiKey;
                            options.ApiKeyHeaderName = string.IsNullOrWhiteSpace(
                                controlPlane.ApiKeyHeaderName
                            )
                                ? "X-Api-Key"
                                : controlPlane.ApiKeyHeaderName;
                            options.AllowApiKeyInQuery = controlPlane.AllowApiKeyInQuery;
                        }
                    }

                    // 2. Try explicit Gateway:ApiAuth section (legacy override)
                    config.GetSection(GatewayApiAuthOptions.SectionName).Bind(options);

                    // 3. If still None, auto-detect from Gateway:Dashboard
                    if (options.Mode == GatewayApiAuthMode.None)
                    {
                        var dash = config.GetSection("Gateway:Dashboard");
                        var pwd = dash["JwtPassword"];
                        if (!string.IsNullOrWhiteSpace(pwd))
                        {
                            options.Mode = GatewayApiAuthMode.BasicAuth;
                            options.Password = pwd;
                            options.Username = string.Equals(
                                dash["AuthMode"],
                                "CustomJwt",
                                StringComparison.OrdinalIgnoreCase
                            )
                                ? dash["JwtUsername"] ?? "admin"
                                : "admin";
                        }
                    }
                }
            )
            .Configure(configureOptions ?? (_ => { }));

        return services;
    }
}
