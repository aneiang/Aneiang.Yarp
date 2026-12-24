using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Aneiang.Yarp.Plugins;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Plugin;

/// <summary>External plugin discovery and load result. Discovery never loads the entry assembly.</summary>
public sealed record ExternalPluginRegistration(
    PluginManifest Manifest,
    string ManifestPath,
    ExternalPluginRegistrationStatus Status,
    string? Error = null,
    bool IsCollectible = false,
    bool? IsLoadContextAlive = null
);

/// <summary>Discovers plugin.json files without loading plugin assemblies and activates enabled plugins in collectible contexts.</summary>
public sealed class ExternalGatewayPluginHost : IDisposable
{
    /// <summary>
    /// A plugin id becomes a directory name, so it is restricted to one safe path segment. Without
    /// this an <c>"id": "../../../app"</c> manifest installs outside the plugin root — and the
    /// installer deletes the target directory before copying into it.
    /// </summary>
    private static readonly Regex PluginIdPattern = new(
        "^[a-z0-9][a-z0-9._-]{0,63}$",
        RegexOptions.CultureInvariant
    );

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ILogger<ExternalGatewayPluginHost> _logger;
    private readonly string _pluginRoot;
    private readonly Dictionary<string, ExternalPluginRegistration> _registrations = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly Dictionary<string, LoadedExternalPlugin> _loaded = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly Dictionary<string, WeakReference> _unloadingContexts = new(
        StringComparer.OrdinalIgnoreCase
    );

    public ExternalGatewayPluginHost(
        IHostEnvironment environment,
        IConfiguration configuration,
        ILogger<ExternalGatewayPluginHost> logger
    )
    {
        _logger = logger;
        var configuredRoot = configuration["Gateway:Dashboard:PluginDirectory"];
        _pluginRoot = Path.GetFullPath(
            string.IsNullOrWhiteSpace(configuredRoot)
                ? Path.Combine(environment.ContentRootPath, "plugins")
            : Path.IsPathRooted(configuredRoot) ? configuredRoot
            : Path.Combine(environment.ContentRootPath, configuredRoot)
        );

        Discover();
    }

    public IReadOnlyList<ExternalPluginRegistration> Registrations
    {
        get
        {
            RefreshUnloadStatuses();
            return _registrations
                .Values.OrderBy(x => x.Manifest.Order)
                .ThenBy(x => x.Manifest.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public IReadOnlyList<PluginManifest> Manifests =>
        Registrations.Select(x => x.Manifest).ToList();

    public IReadOnlyList<IGatewayPlugin> LoadedPlugins =>
        _loaded.Values.Select(x => x.Plugin).ToList();

    public void ActivateEnabled(
        Func<string, bool> isEnabled,
        IReadOnlyDictionary<string, PluginManifest> availableManifests
    )
    {
        foreach (var registration in Registrations)
        {
            var pluginId = registration.Manifest.Id;
            if (registration.Status == ExternalPluginRegistrationStatus.InvalidManifest)
                continue;

            if (!isEnabled(pluginId))
            {
                UpdateStatus(pluginId, ExternalPluginRegistrationStatus.Disabled);
                continue;
            }

            var dependencyErrors = PluginDependencyValidator.Validate(
                registration.Manifest,
                availableManifests
            );
            if (dependencyErrors.Count > 0)
            {
                UpdateStatus(
                    pluginId,
                    ExternalPluginRegistrationStatus.DependencyUnsatisfied,
                    string.Join("; ", dependencyErrors)
                );
                continue;
            }

            Load(registration);
        }
    }

    public bool TryActivate(
        string pluginId,
        IReadOnlyDictionary<string, PluginManifest> availableManifests,
        out string? error
    )
    {
        error = null;
        if (!_registrations.TryGetValue(pluginId, out var registration))
        {
            error = $"External plugin '{pluginId}' was not discovered.";
            return false;
        }

        if (_loaded.ContainsKey(pluginId))
            return true;

        var dependencyErrors = PluginDependencyValidator.Validate(
            registration.Manifest,
            availableManifests
        );
        if (dependencyErrors.Count > 0)
        {
            error = string.Join("; ", dependencyErrors);
            UpdateStatus(pluginId, ExternalPluginRegistrationStatus.DependencyUnsatisfied, error);
            return false;
        }

        return Load(registration, out error);
    }

    public void Deactivate(string pluginId)
    {
        if (_loaded.Remove(pluginId, out var loaded))
        {
            var contextReference = new WeakReference(loaded.Context, trackResurrection: false);
            _unloadingContexts[pluginId] = contextReference;
            loaded.Context.Unload();
            loaded = null;
            UpdateStatus(
                pluginId,
                ExternalPluginRegistrationStatus.UnloadPending,
                isCollectible: true,
                isLoadContextAlive: contextReference.IsAlive
            );
            return;
        }

        if (_registrations.ContainsKey(pluginId))
            UpdateStatus(pluginId, ExternalPluginRegistrationStatus.Disabled);
    }

    private void Discover()
    {
        if (!Directory.Exists(_pluginRoot))
            return;

        foreach (
            var manifestPath in Directory.EnumerateFiles(
                _pluginRoot,
                "plugin.json",
                SearchOption.AllDirectories
            )
        )
        {
            try
            {
                using var stream = File.OpenRead(manifestPath);
                var manifest = JsonSerializer.Deserialize<PluginManifest>(stream, JsonOptions)
                    ?? throw new InvalidDataException("Manifest is empty.");
                ValidateManifest(manifest, manifestPath);
                if (_registrations.ContainsKey(manifest.Id))
                    throw new InvalidDataException($"Duplicate plugin id '{manifest.Id}'.");

                _registrations[manifest.Id] = new ExternalPluginRegistration(
                    manifest,
                    manifestPath,
                    ExternalPluginRegistrationStatus.Discovered
                );
            }
            catch (Exception ex)
            {
                var fallbackId = $"invalid:{Path.GetRelativePath(_pluginRoot, manifestPath)}";
                var invalid = new PluginManifest(
                    fallbackId,
                    Path.GetFileName(Path.GetDirectoryName(manifestPath)) ?? fallbackId,
                    "0.0.0",
                    [],
                    [],
                    0,
                    new PluginResourceRequirements(),
                    [],
                    "Invalid external plugin manifest."
                );
                _registrations[fallbackId] = new ExternalPluginRegistration(
                    invalid,
                    manifestPath,
                    ExternalPluginRegistrationStatus.InvalidManifest,
                    ex.Message
                );
                _logger.LogWarning(
                    ex,
                    "External plugin manifest {ManifestPath} is invalid",
                    manifestPath
                );
            }
        }
    }

    public bool HasManifest(string pluginId) => _registrations.ContainsKey(pluginId);

    public ExternalPluginRuntimeLoad LoadRuntime(string pluginId)
    {
        if (!_registrations.TryGetValue(pluginId, out var registration))
            throw new KeyNotFoundException(
                $"External plugin manifest '{pluginId}' was not discovered."
            );
        CollectiblePluginLoadContext? context = null;
        try
        {
            var manifest = registration.Manifest;
            var pluginDirectory = Path.GetDirectoryName(registration.ManifestPath)!;
            var assemblyPath = EnsureWithin(pluginDirectory, manifest.EntryAssembly!);
            if (!File.Exists(assemblyPath))
                throw new FileNotFoundException(
                    "Plugin entry assembly was not found.",
                    assemblyPath
                );

            context = new CollectiblePluginLoadContext(assemblyPath);
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            var entryType = assembly.GetType(
                manifest.EntryType!,
                throwOnError: true,
                ignoreCase: false
            )!;
            if (!typeof(IGatewayPlugin).IsAssignableFrom(entryType))
                throw new InvalidCastException(
                    $"Entry type '{manifest.EntryType}' does not implement {nameof(IGatewayPlugin)}."
                );

            var plugin = (IGatewayPlugin)(
                Activator.CreateInstance(entryType)
                ?? throw new InvalidOperationException(
                    $"Could not create plugin entry type '{manifest.EntryType}'."
                )
            );
            if (!string.Equals(plugin.PluginId, manifest.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Entry plugin id '{plugin.PluginId}' does not match manifest id '{manifest.Id}'."
                );

            UpdateStatus(
                manifest.Id,
                ExternalPluginRegistrationStatus.Loaded,
                isCollectible: true,
                isLoadContextAlive: true
            );
            _logger.LogInformation(
                "External plugin {PluginId} v{Version} loaded into a candidate runtime domain from {AssemblyPath}",
                manifest.Id,
                manifest.Version,
                assemblyPath
            );
            return new ExternalPluginRuntimeLoad(
                plugin,
                context,
                reference => TrackRuntimeUnload(manifest.Id, reference),
                ex =>
                    _logger.LogDebug(
                        ex,
                        "External plugin {PluginId} failed to stop its runtime resource during unload",
                        manifest.Id
                    )
            );
        }
        catch (Exception ex)
        {
            context?.Unload();
            UpdateStatus(
                registration.Manifest.Id,
                ExternalPluginRegistrationStatus.LoadFailed,
                ex.Message
            );
            _logger.LogError(
                ex,
                "External plugin {PluginId} failed to load",
                registration.Manifest.Id
            );
            throw;
        }
    }

    private void TrackRuntimeUnload(string pluginId, WeakReference contextReference)
    {
        _unloadingContexts[pluginId] = contextReference;
        UpdateStatus(
            pluginId,
            ExternalPluginRegistrationStatus.UnloadPending,
            isCollectible: true,
            isLoadContextAlive: true
        );
    }

    private bool Load(ExternalPluginRegistration registration) => Load(registration, out _);

    private bool Load(ExternalPluginRegistration registration, out string? error)
    {
        try
        {
            var runtime = LoadRuntime(registration.Manifest.Id);
            _unloadingContexts.Remove(registration.Manifest.Id);
            _loaded[registration.Manifest.Id] = new LoadedExternalPlugin(
                runtime.Plugin,
                runtime.DetachContext()
            );
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Rejects a manifest the host cannot honour, with a message that names the field and the fix.
    /// </summary>
    /// <remarks>
    /// Everything here fails at discovery/install time on purpose. The alternative - accepting the
    /// manifest and failing later - has produced both of the confusing states this host has seen:
    /// a plugin that installs, loads, reports healthy and then never runs (missing entry assembly
    /// resolved to an empty pipeline), and a binding save that returns 500 because the plugin never
    /// declared <c>schemas</c>.
    /// </remarks>
    private void ValidateManifest(PluginManifest manifest, string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id))
            throw new InvalidDataException("id is required.");
        if (!PluginIdPattern.IsMatch(manifest.Id))
            throw new InvalidDataException(
                $"id '{manifest.Id}' is not a valid plugin id: it must start with a lowercase letter or digit and contain only [a-z0-9._-], up to 64 characters."
            );
        if (string.IsNullOrWhiteSpace(manifest.Name))
            throw new InvalidDataException("name is required.");
        if (!SemanticVersion.TryParse(manifest.Version, out _))
            throw new InvalidDataException(
                $"version '{manifest.Version}' is not semantic versioning compatible."
            );
        if (string.IsNullOrWhiteSpace(manifest.EntryAssembly))
            throw new InvalidDataException("entryAssembly is required for external plugins.");
        if (string.IsNullOrWhiteSpace(manifest.EntryType))
            throw new InvalidDataException("entryType is required for external plugins.");
        if (Path.IsPathRooted(manifest.EntryAssembly))
            throw new InvalidDataException("entryAssembly must be relative to plugin.json.");

        if (manifest.Scopes is null || manifest.Scopes.Count == 0)
            throw new InvalidDataException(
                "scopes is required: declare at least one of \"Route\" or \"Cluster\", otherwise there is nothing this plugin can be bound to."
            );

        /* The assembly has to sit next to plugin.json in the source directory being installed from,
           so this check covers install and upgrade as well as discovery. */
        var pluginDirectory = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrEmpty(pluginDirectory))
        {
            var assemblyPath = Path.Combine(pluginDirectory, manifest.EntryAssembly);
            if (!File.Exists(assemblyPath))
                throw new InvalidDataException(
                    $"entryAssembly '{manifest.EntryAssembly}' was not found next to plugin.json in '{pluginDirectory}'. Publish the plugin (dotnet publish) and install the publish output, not the project directory."
                );

            /* Reading the metadata name costs a file open and catches the most common packaging
               mistake - a .dll that is actually a text file, a zip, or a 0-byte leftover from a
               half-finished copy. Without it the plugin installs, reports enabled, and only fails
               when the runtime domain tries to load it. */
            try
            {
                System.Reflection.AssemblyName.GetAssemblyName(assemblyPath);
            }
            catch (Exception exception)
                when (exception is BadImageFormatException or FileLoadException)
            {
                throw new InvalidDataException(
                    $"entryAssembly '{manifest.EntryAssembly}' is not a loadable .NET assembly ({exception.GetType().Name}). Build it for the host's target framework and reinstall."
                );
            }
        }

        ValidateSchemas(manifest);
    }

    /// <summary>
    /// Checks the configuration schemas the console renders binding forms from.
    /// </summary>
    /// <remarks>
    /// The rules are the ones the host actually relies on, not the whole JSON Schema spec: a schema
    /// that is syntactically valid but shaped differently silently produces a form with no fields,
    /// which reads as "the plugin has no settings" rather than as an error.
    /// </remarks>
    private void ValidateSchemas(PluginManifest manifest)
    {
        if (manifest.Schemas is null)
            throw new InvalidDataException(
                "schemas is required. Declare one entry per configuration version, or use an empty array (\"schemas\": []) for a plugin that takes no configuration."
            );

        var seenVersions = new HashSet<int>();
        for (var index = 0; index < manifest.Schemas.Count; index++)
        {
            var schema = manifest.Schemas[index];
            var label = $"schemas[{index}]";
            if (schema is null)
                throw new InvalidDataException($"{label} is null.");

            if (schema.Version < 1)
                throw new InvalidDataException(
                    $"{label}.version must be 1 or greater (got {schema.Version}); versions are integers and the binding stores the one it was saved with."
                );
            if (!seenVersions.Add(schema.Version))
                throw new InvalidDataException(
                    $"{label}.version {schema.Version} is declared more than once; every schema version must appear exactly once."
                );

            var raw = schema.ConfigJsonSchema;
            if (string.IsNullOrWhiteSpace(raw))
                throw new InvalidDataException(
                    $"{label}.configJsonSchema is empty. It must be a JSON string containing the schema, e.g. \"configJsonSchema\": \"{{\\\"type\\\":\\\"object\\\",\\\"properties\\\":{{}}}}\"."
                );

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(raw);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException(
                    $"{label}.configJsonSchema is not valid JSON: {exception.Message} Remember that the schema is a JSON *string* inside plugin.json, so its own double quotes must be escaped."
                );
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException(
                        $"{label}.configJsonSchema must be a JSON object; got {root.ValueKind}."
                    );

                if (
                    !root.TryGetProperty("type", out var type)
                    || type.ValueKind != JsonValueKind.String
                    || !string.Equals(type.GetString(), "object", StringComparison.Ordinal)
                )
                    throw new InvalidDataException(
                        $"{label}.configJsonSchema must declare \"type\": \"object\" at the root. Without it the console renders no binding form at all, while the server still validates the saved JSON."
                    );

                WarnOnUnsupportedKeywords(root, label);
            }
        }
    }

    /// <summary>
    /// Logs the keywords this host's validator and form renderer do not implement.
    /// </summary>
    /// <remarks>
    /// These are warnings, not errors: a schema may legitimately carry annotations for other tools.
    /// <c>$ref</c> is the one worth shouting about - a schema that delegates its properties to a
    /// definition looks complete in review and constrains nothing at runtime.
    /// </remarks>
    private void WarnOnUnsupportedKeywords(JsonElement root, string label)
    {
        var pending = new Queue<JsonElement>();
        pending.Enqueue(root);
        var reported = new HashSet<string>(StringComparer.Ordinal);

        while (pending.Count > 0)
        {
            var element = pending.Dequeue();
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (
                        (
                            property.NameEquals("$ref")
                            || property.NameEquals("$defs")
                            || property.NameEquals("if")
                            || property.NameEquals("not")
                            || property.NameEquals("patternProperties")
                        ) && reported.Add(property.Name)
                    )
                    {
                        _logger.LogWarning(
                            "Plugin manifest schema {Schema}: '{Keyword}' is not supported by this host and will be ignored when validating and rendering configuration",
                            label,
                            property.Name
                        );
                    }

                    pending.Enqueue(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                    pending.Enqueue(item);
            }
        }
    }

    /// <summary>
    /// Resolves a path inside <paramref name="root"/> and refuses anything that would land outside it.
    /// </summary>
    /// <remarks>
    /// The check is on the resolved path, not on the input text: <c>a/../../b</c> looks harmless
    /// until <see cref="Path.GetFullPath(string)"/> collapses it. The trailing separator in the
    /// boundary is what stops <c>/plugins-evil</c> from passing as <c>/plugins</c>.
    /// </remarks>
    internal static string EnsureWithin(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, relative));
        var boundary = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(boundary, PathComparison))
            throw new InvalidDataException($"'{relative}' resolves outside '{fullRoot}'.");

        return candidate;
    }

    private void UpdateStatus(
        string pluginId,
        ExternalPluginRegistrationStatus status,
        string? error = null,
        bool isCollectible = false,
        bool? isLoadContextAlive = null
    )
    {
        var current = _registrations[pluginId];
        _registrations[pluginId] = current with
        {
            Status = status,
            Error = error,
            IsCollectible = isCollectible,
            IsLoadContextAlive = isLoadContextAlive,
        };
    }

    private void RefreshUnloadStatuses()
    {
        foreach (var (pluginId, contextReference) in _unloadingContexts.ToArray())
        {
            /* The plugin was disabled and then enabled again: the new instance is already loaded,
               so the old context's lifetime must not keep overwriting the status with
               UnloadPending. Drop the stale tracking entry instead. */
            if (_loaded.ContainsKey(pluginId))
            {
                _unloadingContexts.Remove(pluginId);
                continue;
            }

            if (contextReference.IsAlive)
            {
                UpdateStatus(
                    pluginId,
                    ExternalPluginRegistrationStatus.UnloadPending,
                    isCollectible: true,
                    isLoadContextAlive: true
                );
                continue;
            }

            UpdateStatus(
                pluginId,
                ExternalPluginRegistrationStatus.Unloaded,
                isCollectible: true,
                isLoadContextAlive: false
            );
            _unloadingContexts.Remove(pluginId);
        }
    }

    /// <summary>Install a plugin from a source directory by copying it into the plugin root and re-discovering.</summary>
    /// <param name="sourceDirectory">Directory containing plugin.json and the plugin assemblies.</param>
    /// <param name="isIdReserved">
    /// Optional check for ids the host cannot hand to an external plugin (built-ins). Without it an
    /// external plugin that reuses a built-in id installs, appears in the market, and is then silently
    /// dropped when the manifests are merged - the worst possible outcome to debug.
    /// </param>
    /// <param name="error">Human-readable reason when the install is refused.</param>
    public bool TryInstall(
        string sourceDirectory,
        Func<string, bool>? isIdReserved,
        out string? error
    )
    {
        error = null;
        try
        {
            if (!Directory.Exists(sourceDirectory))
            {
                error = $"Source directory '{sourceDirectory}' does not exist.";
                return false;
            }

            var manifestPath = Path.Combine(sourceDirectory, "plugin.json");
            if (!File.Exists(manifestPath))
            {
                error = "Source directory does not contain a plugin.json manifest.";
                return false;
            }

            PluginManifest manifest;
            using (var stream = File.OpenRead(manifestPath))
            {
                manifest = JsonSerializer.Deserialize<PluginManifest>(stream, JsonOptions)
                    ?? throw new InvalidDataException("Manifest is empty.");
                ValidateManifest(manifest, manifestPath);
            }

            if (_registrations.ContainsKey(manifest.Id))
            {
                error = $"Plugin '{manifest.Id}' is already registered. Use upgrade instead.";
                return false;
            }

            if (isIdReserved != null && isIdReserved(manifest.Id))
            {
                error =
                    $"Plugin id '{manifest.Id}' is already used by a built-in plugin. Rename the plugin before installing.";
                return false;
            }

            var targetDir = EnsureWithin(_pluginRoot, manifest.Id);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);
            CopyDirectory(sourceDirectory, targetDir);

            var newManifestPath = Path.Combine(targetDir, "plugin.json");
            _registrations[manifest.Id] = new ExternalPluginRegistration(
                manifest,
                newManifestPath,
                ExternalPluginRegistrationStatus.Discovered
            );

            _logger.LogInformation(
                "External plugin {PluginId} v{Version} installed from {Source}",
                manifest.Id,
                manifest.Version,
                sourceDirectory
            );
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError(ex, "Failed to install plugin from {Source}", sourceDirectory);
            return false;
        }
    }

    /// <summary>Uninstall an external plugin: deactivate, delete directory, remove registration.</summary>
    public bool TryUninstall(string pluginId, out string? error)
    {
        error = null;
        if (!_registrations.TryGetValue(pluginId, out var registration))
        {
            error = $"External plugin '{pluginId}' was not found.";
            return false;
        }

        if (registration.Status == ExternalPluginRegistrationStatus.InvalidManifest)
        {
            error = "Cannot uninstall a plugin with an invalid manifest.";
            return false;
        }

        if (_loaded.ContainsKey(pluginId))
        {
            error = "Plugin must be disabled before uninstalling.";
            return false;
        }

        try
        {
            var pluginDir = Path.GetDirectoryName(registration.ManifestPath);
            if (string.IsNullOrEmpty(pluginDir))
            {
                error = "Plugin directory could not be resolved.";
                return false;
            }

            // Discovery only ever produces paths under the root, but a recursive delete is not an
            // operation to run on a path that an operator-influenced value once formed.
            pluginDir = EnsureWithin(_pluginRoot, Path.GetRelativePath(_pluginRoot, pluginDir));

            if (Directory.Exists(pluginDir))
                Directory.Delete(pluginDir, recursive: true);

            _registrations.Remove(pluginId);
            _unloadingContexts.Remove(pluginId);
            _logger.LogInformation("External plugin {PluginId} uninstalled", pluginId);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError(ex, "Failed to uninstall plugin {PluginId}", pluginId);
            return false;
        }
    }

    /// <summary>Upgrade an external plugin: deactivate, replace files, re-discover.</summary>
    public bool TryUpgrade(string pluginId, string sourceDirectory, out string? error)
    {
        error = null;
        if (!_registrations.TryGetValue(pluginId, out var registration))
        {
            error = $"External plugin '{pluginId}' was not found.";
            return false;
        }

        if (_loaded.ContainsKey(pluginId))
        {
            error = "Plugin must be disabled before upgrading.";
            return false;
        }

        try
        {
            var sourceManifestPath = Path.Combine(sourceDirectory, "plugin.json");
            if (!File.Exists(sourceManifestPath))
            {
                error = "Source directory does not contain a plugin.json manifest.";
                return false;
            }

            PluginManifest newManifest;
            using (var stream = File.OpenRead(sourceManifestPath))
            {
                newManifest = JsonSerializer.Deserialize<PluginManifest>(stream, JsonOptions)
                    ?? throw new InvalidDataException("Manifest is empty.");
                ValidateManifest(newManifest, sourceManifestPath);
            }

            if (!string.Equals(newManifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Manifest id '{newManifest.Id}' does not match expected '{pluginId}'.";
                return false;
            }

            var pluginDir = Path.GetDirectoryName(registration.ManifestPath)!;
            Directory.Delete(pluginDir, recursive: true);
            CopyDirectory(sourceDirectory, pluginDir);

            var upgradedManifestPath = Path.Combine(pluginDir, "plugin.json");
            _registrations[pluginId] = new ExternalPluginRegistration(
                newManifest,
                upgradedManifestPath,
                ExternalPluginRegistrationStatus.Discovered
            );

            _logger.LogInformation(
                "External plugin {PluginId} upgraded to v{Version}",
                pluginId,
                newManifest.Version
            );
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError(ex, "Failed to upgrade plugin {PluginId}", pluginId);
            return false;
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var dest = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    public void Dispose()
    {
        foreach (var pluginId in _loaded.Keys.ToArray())
            Deactivate(pluginId);
        _loaded.Clear();
    }

    private sealed record LoadedExternalPlugin(IGatewayPlugin Plugin, AssemblyLoadContext Context);

    private sealed class CollectiblePluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly string _contractAssemblyName = typeof(IGatewayPlugin)
            .Assembly.GetName()
            .Name!;

        public CollectiblePluginLoadContext(string entryAssemblyPath)
            : base(
                $"GatewayPlugin:{Path.GetFileNameWithoutExtension(entryAssemblyPath)}",
                isCollectible: true
            )
        {
            _resolver = new AssemblyDependencyResolver(entryAssemblyPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (
                string.Equals(
                    assemblyName.Name,
                    _contractAssemblyName,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return null;

            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path == null ? null : LoadFromAssemblyPath(path);
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path == null ? nint.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}

public sealed class ExternalPluginRuntimeLoad : IAsyncDisposable
{
    private AssemblyLoadContext? _context;
    private readonly Action<WeakReference> _onUnload;
    private readonly Action<Exception>? _onDisposeError;

    internal ExternalPluginRuntimeLoad(
        IGatewayPlugin plugin,
        AssemblyLoadContext context,
        Action<WeakReference> onUnload,
        Action<Exception>? onDisposeError = null
    )
    {
        Plugin = plugin;
        _context = context;
        _onUnload = onUnload;
        _onDisposeError = onDisposeError;
    }

    public IGatewayPlugin Plugin { get; }

    internal AssemblyLoadContext DetachContext() =>
        Interlocked.Exchange(ref _context, null)
        ?? throw new ObjectDisposedException(nameof(ExternalPluginRuntimeLoad));

    public ValueTask DisposeAsync()
    {
        if (Plugin is IPluginRuntimeResource runtimeResource)
        {
            try
            {
                runtimeResource
                    .StopResourceAsync(CancellationToken.None)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception ex)
            {
                // Unload must continue even if a plugin's own cleanup fails: the collectible
                // ALC still has to be released. Logged through the host's logger.
                _onDisposeError?.Invoke(ex);
            }
        }
        if (Plugin is IDisposable disposable)
            disposable.Dispose();
        var context = Interlocked.Exchange(ref _context, null);
        if (context != null)
        {
            var reference = new WeakReference(context, trackResurrection: false);
            context.Unload();
            _onUnload(reference);
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>Semantic-version dependency validation used before an external assembly is loaded.</summary>
public static class PluginDependencyValidator
{
    public static IReadOnlyList<string> Validate(
        PluginManifest manifest,
        IReadOnlyDictionary<string, PluginManifest> available
    )
    {
        var errors = new List<string>();
        foreach (var dependency in manifest.Dependencies ?? [])
        {
            if (!available.TryGetValue(dependency.PluginId, out var dependencyManifest))
            {
                errors.Add($"Missing dependency '{dependency.PluginId}'.");
                continue;
            }

            if (!SemanticVersion.TryParse(dependencyManifest.Version, out var actual))
            {
                errors.Add(
                    $"Dependency '{dependency.PluginId}' has invalid version '{dependencyManifest.Version}'."
                );
                continue;
            }

            if (
                !SemanticVersionConstraint.IsSatisfied(
                    actual,
                    dependency.MinimumVersion,
                    out var constraintError
                )
            )
                errors.Add(
                    $"Dependency '{dependency.PluginId}' version {dependencyManifest.Version} does not satisfy '{dependency.MinimumVersion}': {constraintError}"
                );
        }
        return errors;
    }
}

internal readonly record struct SemanticVersion(int Major, int Minor, int Patch, string? PreRelease)
    : IComparable<SemanticVersion>
{
    public static bool TryParse(string? value, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var coreAndMetadata = value.Trim().TrimStart('v', 'V').Split('+', 2)[0];
        var parts = coreAndMetadata.Split('-', 2);
        var numbers = parts[0].Split('.');
        if (numbers.Length is < 1 or > 3 || !TryParseCoreNumber(numbers[0], out var major))
            return false;
        var minor = 0;
        var patch = 0;
        if (numbers.Length > 1 && !TryParseCoreNumber(numbers[1], out minor))
            return false;
        if (numbers.Length > 2 && !TryParseCoreNumber(numbers[2], out patch))
            return false;
        var preRelease = parts.Length == 2 ? parts[1] : null;
        if (preRelease != null && !IsValidPreRelease(preRelease))
            return false;
        version = new SemanticVersion(major, minor, patch, preRelease);
        return true;
    }

    private static bool TryParseCoreNumber(string value, out int number) =>
        int.TryParse(value, out number) && number >= 0 && (value.Length == 1 || value[0] != '0');

    private static bool IsValidPreRelease(string value) =>
        value.Length > 0
        && value
            .Split('.')
            .All(identifier =>
                identifier.Length > 0
                && identifier.All(character =>
                    char.IsAsciiLetterOrDigit(character) || character == '-'
                )
                && (!identifier.All(char.IsDigit) || identifier.Length == 1 || identifier[0] != '0')
            );

    public int CompareTo(SemanticVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result != 0)
            return result;
        result = Minor.CompareTo(other.Minor);
        if (result != 0)
            return result;
        result = Patch.CompareTo(other.Patch);
        if (result != 0)
            return result;
        if (PreRelease == null && other.PreRelease != null)
            return 1;
        if (PreRelease != null && other.PreRelease == null)
            return -1;
        if (PreRelease == null)
            return 0;

        var identifiers = PreRelease.Split('.');
        var otherIdentifiers = other.PreRelease!.Split('.');
        for (var index = 0; index < Math.Min(identifiers.Length, otherIdentifiers.Length); index++)
        {
            var identifier = identifiers[index];
            var otherIdentifier = otherIdentifiers[index];
            var numeric = int.TryParse(identifier, out var numericValue);
            var otherNumeric = int.TryParse(otherIdentifier, out var otherNumericValue);
            if (numeric && otherNumeric)
            {
                result = numericValue.CompareTo(otherNumericValue);
            }
            else if (numeric != otherNumeric)
            {
                result = numeric ? -1 : 1;
            }
            else
            {
                result = string.Compare(identifier, otherIdentifier, StringComparison.Ordinal);
            }

            if (result != 0)
                return result;
        }

        return identifiers.Length.CompareTo(otherIdentifiers.Length);
    }
}

internal static class SemanticVersionConstraint
{
    public static bool IsSatisfied(SemanticVersion actual, string? constraint, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(constraint))
            return true;

        var comparators = constraint.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        foreach (var comparator in comparators)
        {
            var op =
                comparator.StartsWith(">=", StringComparison.Ordinal) ? ">="
                : comparator.StartsWith("<=", StringComparison.Ordinal) ? "<="
                : comparator.StartsWith(">", StringComparison.Ordinal) ? ">"
                : comparator.StartsWith("<", StringComparison.Ordinal) ? "<"
                : comparator.StartsWith("=", StringComparison.Ordinal) ? "="
                : ">=";
            var versionText =
                op == ">=" && !comparator.StartsWith(">=", StringComparison.Ordinal)
                    ? comparator
                    : comparator[op.Length..];
            if (!SemanticVersion.TryParse(versionText, out var required))
            {
                error = $"invalid semantic version comparator '{comparator}'";
                return false;
            }

            var comparison = actual.CompareTo(required);
            var satisfied = op switch
            {
                ">=" => comparison >= 0,
                "<=" => comparison <= 0,
                ">" => comparison > 0,
                "<" => comparison < 0,
                "=" => comparison == 0,
                _ => false,
            };
            if (!satisfied)
                return false;
        }

        return true;
    }
}
