using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Behaviour snapshot for the lifecycle pipeline extracted out of DynamicYarpConfigService:
/// startup loading, static-config merge, and environment switching. The critical contract is
/// that editing a non-runtime environment never touches live traffic, and a failed reload
/// rolls the editing view back rather than leaving it half-open.
/// </summary>
public class ConfigLifecycleServiceTests
{
    private static (
        ConfigLifecycleService Svc,
        DynamicConfigState State,
        FakePersister Persister,
        FakePublisher Publisher,
        FakeEnvironments Envs
    ) Build(string runtime = "prod", string current = "prod")
    {
        var state = new DynamicConfigState();
        state.EnsureInitialized();
        var persister = new FakePersister();
        var publisher = new FakePublisher();
        var envs = new FakeEnvironments(runtime, current);
        var svc = new ConfigLifecycleService(
            state,
            new SemaphoreSlim(1, 1),
            persister,
            publisher,
            envs,
            NullLogger.Instance
        );
        return (svc, state, persister, publisher, envs);
    }

    // ---------- LoadOnStartupAsync ----------

    [Fact]
    public async Task LoadOnStartup_LoadsPersistedConfig_AndPublishes()
    {
        var (svc, state, persister, publisher, _) = Build();
        persister.LoadResult = new GatewayDynamicConfig
        {
            Routes = new()
            {
                new DynamicRouteConfig { Config = new RouteConfig { RouteId = "r1" } },
            },
        };

        await svc.LoadOnStartupAsync();

        Assert.Single(state.Config.Routes);
        Assert.Equal(1, publisher.PublishCount);
    }

    [Fact]
    public async Task LoadOnStartup_LoadFailure_LeavesEmptyConfig_AndStillReturns()
    {
        var (svc, state, persister, publisher, _) = Build();
        persister.ThrowOnLoad = true;

        await svc.LoadOnStartupAsync(); // must not throw

        Assert.Empty(state.Config.Routes);
        Assert.Equal(0, publisher.PublishCount);
    }

    [Fact]
    public async Task LoadOnStartup_MergesStaticRoutes_AndMarksThemAsConfigSource()
    {
        var (svc, state, _, _, _) = Build();
        state.StaticRoutes = new[]
        {
            new RouteConfig { RouteId = "static-r", ClusterId = "c1" },
        };
        state.StaticClusters = new[] { new ClusterConfig { ClusterId = "c1" } };

        await svc.LoadOnStartupAsync();

        var staticRoute = Assert.Single(state.Config.Routes);
        Assert.Equal("static-r", staticRoute.Config.RouteId);
        Assert.Equal("config", staticRoute.Source);
        Assert.Contains("static-r", state.StaticRouteIds);
        Assert.Single(state.Config.Clusters);
    }

    [Fact]
    public async Task LoadOnStartup_DropsStaleConfigSourceRoutes_ButKeepsDynamicOnes()
    {
        var (svc, state, persister, _, _) = Build();
        persister.LoadResult = new GatewayDynamicConfig
        {
            Routes = new()
            {
                new DynamicRouteConfig
                {
                    Config = new RouteConfig { RouteId = "stale" },
                    Source = "config",
                },
                new DynamicRouteConfig
                {
                    Config = new RouteConfig { RouteId = "dynamic" },
                    Source = "dynamic",
                },
            },
        };
        state.StaticRoutes = Array.Empty<RouteConfig>();

        await svc.LoadOnStartupAsync();

        Assert.DoesNotContain(state.Config.Routes, r => r.Config.RouteId == "stale");
        Assert.Contains(state.Config.Routes, r => r.Config.RouteId == "dynamic");
    }

    // ---------- SwitchEnvironmentAsync ----------

    [Fact]
    public async Task Switch_ToNonRuntimeEnvironment_DoesNotPublish()
    {
        var (svc, state, _, publisher, _) = Build(runtime: "prod", current: "prod");

        var result = await svc.SwitchEnvironmentAsync("staging");

        Assert.Equal("prod", result.PreviousEnvironment);
        Assert.Equal("staging", result.CurrentEnvironment);
        Assert.Equal("prod", result.RuntimeEnvironment);
        Assert.False(result.Published);
        Assert.Equal(0, publisher.PublishCount);
        Assert.Equal(0, state.Version);
    }

    [Fact]
    public async Task Switch_ToRuntimeEnvironment_PublishesAndBumpsVersion()
    {
        var (svc, state, _, publisher, _) = Build(runtime: "prod", current: "staging");

        var result = await svc.SwitchEnvironmentAsync("prod");

        Assert.True(result.Published);
        Assert.Equal(1, publisher.PublishCount);
        Assert.Equal(1, state.Version);
    }

    [Fact]
    public async Task Switch_ReloadsWorkingSet_FromTargetStore()
    {
        var (svc, state, persister, _, _) = Build(runtime: "prod", current: "prod");
        persister.LoadResult = new GatewayDynamicConfig
        {
            Routes = new()
            {
                new DynamicRouteConfig { Config = new RouteConfig { RouteId = "from-staging" } },
            },
        };

        await svc.SwitchEnvironmentAsync("staging");

        Assert.Single(state.Config.Routes);
        Assert.Equal("from-staging", state.Config.Routes[0].Config.RouteId);
    }

    [Fact]
    public async Task Switch_LoadFailure_RollsBackEditingView_AndRethrows()
    {
        var (svc, _, persister, _, envs) = Build(runtime: "prod", current: "prod");
        persister.ThrowOnLoad = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.SwitchEnvironmentAsync("staging")
        );
        Assert.Equal("prod", envs.CurrentEnvironment);
    }

    [Fact]
    public async Task Switch_UnknownEnvironment_ThrowsBeforeChangingView()
    {
        var (svc, _, _, _, envs) = Build(runtime: "prod", current: "prod");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.SwitchEnvironmentAsync("does-not-exist")
        );
        Assert.Equal("prod", envs.CurrentEnvironment);
    }

    // ---------- fakes ----------

    private sealed class FakePersister : IDynamicConfigPersister
    {
        public GatewayDynamicConfig LoadResult { get; set; } = new();
        public bool ThrowOnLoad { get; set; }
        public int SaveCount { get; private set; }

        public Task<GatewayDynamicConfig> LoadAsync()
        {
            if (ThrowOnLoad)
                throw new InvalidOperationException("store unavailable");
            return Task.FromResult(LoadResult);
        }

        public Task SaveAsync(
            GatewayDynamicConfig config,
            string operationName,
            string? targetName = null
        )
        {
            SaveCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakePublisher : IDynamicConfigPublisher
    {
        public int PublishCount { get; private set; }
        public long LastVersion { get; private set; }

        public void Publish(GatewayDynamicConfig config, long version)
        {
            PublishCount++;
            LastVersion = version;
        }

        public ClusterConfig SanitizeCluster(ClusterConfig cluster) => cluster;
    }

    private sealed class FakeEnvironments : IStorageEnvironmentResolver
    {
        public FakeEnvironments(string runtime, string current)
        {
            RuntimeEnvironment = runtime;
            CurrentEnvironment = current;
            Environments = new[]
            {
                new StorageEnvironmentInfo(runtime, true),
                new StorageEnvironmentInfo("staging", false),
            };
        }

        public string RuntimeEnvironment { get; }
        public string CurrentEnvironment { get; private set; }
        public IReadOnlyList<StorageEnvironmentInfo> Environments { get; }
        public bool IsEditingRuntime =>
            string.Equals(
                CurrentEnvironment,
                RuntimeEnvironment,
                StringComparison.OrdinalIgnoreCase
            );

        public void SwitchTo(string environment)
        {
            if (
                !Environments.Any(e =>
                    string.Equals(e.Name, environment, StringComparison.OrdinalIgnoreCase)
                )
            )
                throw new ArgumentException(
                    $"Unknown environment: {environment}",
                    nameof(environment)
                );
            CurrentEnvironment = environment;
        }
    }
}
