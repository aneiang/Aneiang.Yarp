using Microsoft.Extensions.DependencyInjection;

namespace Aneiang.Yarp.Plugins;

/// <summary>
/// Registration contract for both first-party and third-party gateway plugins.
/// </summary>
/// <remarks>
/// <para>
/// The host collects every <see cref="IGatewayPlugin"/> registered in DI through
/// <c>IEnumerable&lt;IGatewayPlugin&gt;</c>. Registering a plugin here is therefore sufficient —
/// no host-side type list needs to be edited. This is the extension point that keeps external
/// plugins on the same footing as built-ins.
/// </para>
/// <para>
/// If the plugin also contributes host-scoped YARP extensions (load-balancing policies or
/// transforms), it must implement <see cref="IGatewayPluginHostServices"/> and be included in
/// the plugin types passed to <see cref="PluginHostServiceExtensions.AddPluginHostServices"/>.
/// </para>
/// </remarks>
public static class GatewayPluginRegistrationExtensions
{
    /// <summary>
    /// Registers a plugin implementation so the host discovers it automatically.
    /// </summary>
    /// <typeparam name="TPlugin">Concrete plugin type.</typeparam>
    public static IServiceCollection AddGatewayPlugin<TPlugin>(this IServiceCollection services)
        where TPlugin : class, IGatewayPlugin
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IGatewayPlugin, TPlugin>();
        return services;
    }

    /// <summary>
    /// Registers a plugin instance so the host discovers it automatically.
    /// Useful when a plugin needs constructor arguments resolved by the host.
    /// </summary>
    public static IServiceCollection AddGatewayPlugin(
        this IServiceCollection services,
        Func<IServiceProvider, IGatewayPlugin> factory
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        services.AddSingleton(factory);
        return services;
    }
}
