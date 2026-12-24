using Aneiang.Yarp.Models;

namespace Aneiang.Yarp.Services;

/// <summary>
/// Owns configuration lifecycle concerns that are orthogonal to CRUD: startup loading,
/// merging appsettings-defined static config, and switching the control plane's editing
/// environment. Extracted from <see cref="DynamicYarpConfigService"/> so these behaviours
/// can be tested without the full hosted-service dependency graph.
/// </summary>
internal interface IConfigLifecycleService
{
    /// <summary>
    /// Loads the working set from persistence on startup, merges static config,
    /// and publishes a snapshot. A load failure leaves an empty working set.
    /// </summary>
    Task LoadOnStartupAsync();

    /// <summary>
    /// Points the editing view at another environment and reloads the working set from it.
    /// Publishes only when the target is the runtime environment.
    /// </summary>
    Task<EnvironmentSwitchResult> SwitchEnvironmentAsync(
        string environment,
        CancellationToken cancellationToken = default
    );
}
