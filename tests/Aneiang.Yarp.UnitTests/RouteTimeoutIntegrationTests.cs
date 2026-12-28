using System.Diagnostics;
using System.Net;
using Aneiang.Yarp.Dashboard.Extensions;
using Aneiang.Yarp.Extensions;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Route-level <c>Timeout</c> / <c>TimeoutPolicy</c> are only real when three pieces line up:
/// the static parser keeps the fields, <c>AddRequestTimeouts</c> registers the services, and
/// <c>UseRequestTimeouts</c> sits in the pipeline. Missing any one of them used to leave the
/// config silently ignored, so this pins the end-to-end behaviour against a real Kestrel
/// proxy and a backend that sleeps far longer than the route timeout.
/// </summary>
public class RouteTimeoutIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan BackendDelay = TimeSpan.FromSeconds(5);

    private readonly string _root;
    private WebApplication? _proxy;
    private WebApplication? _backend;
    private HttpClient? _client;

    public RouteTimeoutIntegrationTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(),
            "yarp-timeout-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_root);
    }

    public async Task InitializeAsync()
    {
        _backend = await StartSlowBackendAsync();
        _proxy = await StartProxyAsync(AddressOf(_backend));
        _client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(AddressOf(_proxy)),
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_proxy != null)
        {
            await _proxy.StopAsync();
            await _proxy.DisposeAsync();
        }
        if (_backend != null)
        {
            await _backend.StopAsync();
            await _backend.DisposeAsync();
        }
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        { /* best effort */
        }
    }

    [Fact]
    public async Task Slow_backend_is_cut_off_at_one_second_and_returns_gateway_timeout()
    {
        var stopwatch = Stopwatch.StartNew();

        using var response = await _client!.GetAsync("/slow");
        stopwatch.Stop();

        // Without AddRequestTimeouts/UseRequestTimeouts YARP logs "TimeoutNotApplied" and the
        // request completes after the backend's 5s sleep with 200 — both assertions fail.
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(4));
    }

    [Fact]
    public void ParseRoutes_reads_timeout_and_policy_fields_from_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Routes:r1:ClusterId"] = "c1",
                    ["Routes:r1:Match:Path"] = "/api/{**catch-all}",
                    ["Routes:r1:Timeout"] = "00:00:01",
                    ["Routes:r1:TimeoutPolicy"] = "gw-timeout-5s",
                    ["Routes:r1:RateLimiterPolicy"] = "gw-rl-10ps",
                    ["Routes:r1:OutputCachePolicy"] = "gw-cache-30s",
                }
            )
            .Build();

        var route = Assert.Single(
            YarpConfigParser.ParseRoutes(configuration.GetSection("Routes"))
        );

        Assert.Equal(TimeSpan.FromSeconds(1), route.Timeout);
        Assert.Equal("gw-timeout-5s", route.TimeoutPolicy);
        Assert.Equal("gw-rl-10ps", route.RateLimiterPolicy);
        Assert.Equal("gw-cache-30s", route.OutputCachePolicy);
    }

    private static async Task<WebApplication> StartSlowBackendAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.Run(async context =>
        {
            if (context.Request.Path == "/slow")
            {
                try
                {
                    await Task.Delay(BackendDelay, context.RequestAborted);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync("backend finished");
                }
                catch (OperationCanceledException)
                {
                    // The proxy aborted the request when the route timeout fired.
                }
                return;
            }

            await context.Response.WriteAsync("ok");
        });

        await app.StartAsync();
        return app;
    }

    private async Task<WebApplication> StartProxyAsync(string backendAddress)
    {
        var storePath = Path.Combine(_root, "gateway-store.db").Replace("\\", "/");

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Gateway:Storage:Sqlite:ConnectionString"] = $"Data Source={storePath}",
                ["ReverseProxy:Routes:slow:ClusterId"] = "slow-cluster",
                ["ReverseProxy:Routes:slow:Match:Path"] = "/slow",
                ["ReverseProxy:Routes:slow:Timeout"] = "00:00:01",
                ["ReverseProxy:Clusters:slow-cluster:Destinations:primary:Address"] =
                    backendAddress,
            }
        );

        builder.Services.AddAneiangYarp(enableRegistration: false);
        builder.Services.AddAneiangStorage();
        builder.Services.AddAneiangYarpDashboard();

        var app = builder.Build();
        app.UseAneiangYarpDashboard();
        await app.StartAsync();
        return app;
    }

    private static string AddressOf(WebApplication app) =>
        app.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
}
