using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Extensions;
using Aneiang.Yarp.Extensions;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// End-to-end smoke test that starts a real Kestrel gateway (AddAneiangYarp +
/// AddAneiangStorage + AddAneiangYarpDashboard), a real downstream backend, and a real
/// SQLite database. It exercises the proxy hot path, dashboard auth/API, the new
/// proxy_logs_requests summary table (in-flight -&gt; completed, gateway vs downstream
/// failures, FTS5 trigram Chinese search, filter dropdown values), and multi-capability
/// plugin binding over HTTP.
/// </summary>
public sealed class GatewaySmokeFixture : IAsyncLifetime
{
    public const string DashboardPrefix = "apigateway";
    private const string Password = "SmokePass123";

    private readonly string _root;
    private WebApplication? _backend;
    private WebApplication? _gateway;
    private HttpClient? _client;

    public string BackendAddress { get; private set; } = string.Empty;
    public string GatewayAddress { get; private set; } = string.Empty;
    public string DatabasePath { get; private set; } = string.Empty;
    public IServiceProvider Services =>
        _gateway?.Services
        ?? throw new InvalidOperationException("Smoke fixture was not initialized.");

    public HttpClient Client =>
        _client ?? throw new InvalidOperationException("Smoke fixture was not initialized.");

    public GatewaySmokeFixture()
    {
        _root = Path.Combine(Path.GetTempPath(), "yarp-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public async Task InitializeAsync()
    {
        _backend = await StartBackendAsync();
        BackendAddress = AddressOf(_backend);
        _gateway = await StartGatewayAsync(BackendAddress);
        GatewayAddress = AddressOf(_gateway);

        _client = new HttpClient(
            new HttpClientHandler
            {
                UseCookies = true,
                UseProxy = false,
                AllowAutoRedirect = false,
            }
        )
        {
            BaseAddress = new Uri(GatewayAddress),
            Timeout = TimeSpan.FromSeconds(20),
        };
        _client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");

        var login = await _client.PostAsJsonAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/login",
            new { username = "admin", password = Password }
        );
        var loginBody = await login.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var doc = JsonDocument.Parse(loginBody);
        Assert.Equal(200, doc.RootElement.GetProperty("code").GetInt32());

        // Proxy log capture is plugin-driven: bind proxy-log to every smoke route through
        // the real dashboard API so the proxy hot path produces log rows.
        var bind = await _client.PostAsJsonAsync(
            $"/{DashboardPrefix}/api/plugin-bindings/batch-create-multi",
            new
            {
                scope = "Route",
                scopeIds = new[] { "smoke-ok", "smoke-status", "smoke-cn", "smoke-slow" },
                overwriteExisting = true,
                bindings = new[]
                {
                    new
                    {
                        pluginId = "proxy-log",
                        configJson = "{}",
                        enabled = true,
                        schemaVersion = 1,
                        order = 0,
                    },
                },
            }
        );
        var bindBody = await bind.Content.ReadAsStringAsync();
        Assert.True(
            bind.StatusCode == HttpStatusCode.OK,
            $"Failed to enable proxy-log plugin binding: {bind.StatusCode} {bindBody}"
        );
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_gateway != null)
        {
            await _gateway.StopAsync();
            await _gateway.DisposeAsync();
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

    /// <summary>
    /// Polls until a condition is met because proxy log persistence runs on a background
    /// channel writer rather than inline with the HTTP response.
    /// </summary>
    public static async Task<JsonElement> WaitUntilJsonAsync(
        Func<Task<JsonElement?>> probe,
        TimeSpan? timeout = null,
        string? reason = null
    )
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(8));
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var result = await probe();
                if (result.HasValue)
                    return result.Value;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException(
            $"Smoke condition was not met within {timeout ?? TimeSpan.FromSeconds(8)}: {reason}"
                + (lastError != null ? $" (last error: {lastError.Message})" : string.Empty)
        );
    }

    public async Task<JsonElement> GetHistoryAsync(string query)
    {
        var response = await Client.GetAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/logs/history?{query}"
        );
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(200, doc.RootElement.GetProperty("code").GetInt32());
        return doc.RootElement.GetProperty("data").Clone();
    }

    public async Task<JsonElement?> FindHistoryByTraceAsync(string traceId)
    {
        var data = await GetHistoryAsync($"traceId={Uri.EscapeDataString(traceId)}&windowHours=1");
        var items = data.GetProperty("items");
        return items.GetArrayLength() > 0 ? items[0].Clone() : null;
    }

    private Task<WebApplication> StartGatewayAsync(string backendAddress)
    {
        DatabasePath = Path.Combine(_root, "gateway-store.db").Replace("\\", "/");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Gateway:Storage:Sqlite:ConnectionString"] = $"Data Source={DatabasePath}",
                ["Gateway:Dashboard:RoutePrefix"] = DashboardPrefix,
                ["Gateway:Dashboard:Auth:AuthMode"] = "DefaultJwt",
                ["Gateway:Dashboard:Auth:JwtPassword"] = Password,
                ["Gateway:Dashboard:Auth:JwtSecret"] = "smoke-only-jwt-secret-at-least-32-chars",
                ["Gateway:Dashboard:ProxyLog:LogPersistenceEnabled"] = "true",
                ["Gateway:Dashboard:ProxyLog:EnableLogSampling"] = "false",
                ["Gateway:Deployment:Mode"] = "AllInOne",
                ["Gateway:Deployment:RequireLoopbackForDashboard"] = "false",

                ["ReverseProxy:Clusters:smoke-cluster:Destinations:primary:Address"] =
                    backendAddress,
                ["ReverseProxy:Clusters:smoke-bind-cluster:Destinations:primary:Address"] =
                    backendAddress,
                ["ReverseProxy:Routes:smoke-ok:ClusterId"] = "smoke-cluster",
                ["ReverseProxy:Routes:smoke-ok:Match:Path"] = "/api/ok",
                ["ReverseProxy:Routes:smoke-ok:Timeout"] = "00:00:05",
                ["ReverseProxy:Routes:smoke-status:ClusterId"] = "smoke-cluster",
                ["ReverseProxy:Routes:smoke-status:Match:Path"] = "/api/status/{code}",
                ["ReverseProxy:Routes:smoke-cn:ClusterId"] = "smoke-cluster",
                ["ReverseProxy:Routes:smoke-cn:Match:Path"] = "/api/cn/{**catch-all}",
                ["ReverseProxy:Routes:smoke-slow:ClusterId"] = "smoke-cluster",
                ["ReverseProxy:Routes:smoke-slow:Match:Path"] = "/api/slow",
                ["ReverseProxy:Routes:smoke-slow:Timeout"] = "00:00:01",
            }
        );

        builder.Services.AddAneiangYarp(enableRegistration: false);
        builder.Services.AddAneiangStorage();
        builder.Services.AddAneiangYarpDashboard();

        var app = builder.Build();
        app.UseRouting();
        app.UseAneiangYarpDashboard();
        app.MapControllers();
        return app.StartAsync().ContinueWith(_ => app, TaskScheduler.Default);
    }

    private static async Task<WebApplication> StartBackendAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.Run(async context =>
        {
            context.Response.Headers["X-Downstream"] = "smoke-backend";
            var path = context.Request.Path.Value ?? string.Empty;

            if (path == "/api/ok")
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(
                    $"{{\"message\":\"pong\",\"query\":\"{context.Request.QueryString}\"}}"
                );
                return;
            }

            if (path.StartsWith("/api/status/", StringComparison.Ordinal))
            {
                var codeText = path["/api/status/".Length..];
                if (int.TryParse(codeText, out var code) && code is >= 400 and <= 599)
                {
                    context.Response.StatusCode = code;
                    await context.Response.WriteAsync($"downstream-error-{code}");
                    return;
                }
            }

            if (path.StartsWith("/api/cn/", StringComparison.Ordinal))
            {
                await context.Response.WriteAsync("中文路径命中");
                return;
            }

            if (path == "/api/slow")
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), context.RequestAborted);
                    await context.Response.WriteAsync("backend finished");
                }
                catch (OperationCanceledException)
                {
                    // Proxy aborted the downstream call when route timeout fired.
                }
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsync("backend 404");
        });

        await app.StartAsync();
        return app;
    }

    private static string AddressOf(WebApplication app) =>
        app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
}

[CollectionDefinition("GatewaySmoke", DisableParallelization = true)]
public sealed class GatewaySmokeCollection;

[Collection("GatewaySmoke")]
public sealed class GatewayEndToEndSmokeTests(GatewaySmokeFixture fixture)
    : IClassFixture<GatewaySmokeFixture>
{
    [Fact]
    public async Task Gateway_boots_and_serves_health_and_dashboard()
    {
        var health = await fixture.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var loginPage = await fixture.Client.GetAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/login"
        );
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
        Assert.Contains(
            "login",
            await loginPage.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase
        );

        var options = await fixture.Client.GetAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/logs/filter-options"
        );
        Assert.Equal(HttpStatusCode.OK, options.StatusCode);
    }

    [Fact]
    public async Task Successful_proxy_request_completes_one_summary_row()
    {
        var response = await fixture.Client.GetAsync("/api/ok?smoke=success");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("smoke-backend", response.Headers.GetValues("X-Downstream").Single());
        Assert.Contains("pong", await response.Content.ReadAsStringAsync());

        var item = await AssertHistoryRowAsync("/api/ok?smoke=success", 200, "smoke-ok");

        // One history row represents the whole request/response transaction.
        Assert.Equal("ProxyTransaction", item.GetProperty("eventType").GetString());
        Assert.Equal("GET", item.GetProperty("method").GetString());
        Assert.Equal("/api/ok?smoke=success", item.GetProperty("upstreamPath").GetString());
        Assert.Equal(200, item.GetProperty("statusCode").GetInt32());
        Assert.True(item.GetProperty("hasResponseBody").GetBoolean());

        // Detail resolves the same request/response payload (request headers + response status).
        var detailResponse = await fixture.Client.GetAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/logs/detail/{item.GetProperty("id").GetInt64()}"
        );
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailDoc = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        var detail = detailDoc.RootElement.GetProperty("data");
        Assert.Equal("/api/ok?smoke=success", detail.GetProperty("upstreamPath").GetString());
        Assert.Equal(200, detail.GetProperty("statusCode").GetInt32());
        Assert.Equal(
            "XMLHttpRequest",
            detail.GetProperty("requestHeaders").GetProperty("X-Requested-With").GetString()
        );

        var traceId = item.GetProperty("traceId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(traceId));

        // One row per TraceId, completed (StatusCode IS NOT NULL), with both meta ids linked.
        await using var conn = new SqliteConnection($"Data Source={fixture.DatabasePath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT StatusCode, ElapsedMs, GatewayError, Destination,
                   RequestMetaId, ResponseMetaId, SearchText,
                   StartedAt, ConfigVersion, InstanceId, PluginChain
            FROM proxy_logs_requests WHERE TraceId = @trace
            """;
        cmd.Parameters.AddWithValue("@trace", traceId!);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "Expected exactly one request summary row.");
        Assert.Equal(200, reader.GetInt32(0));
        Assert.False(reader.IsDBNull(1), "ElapsedMs must be recorded.");
        Assert.True(
            reader.IsDBNull(2) || string.IsNullOrEmpty(reader.GetString(2)),
            "Successful downstream response must have no GatewayError."
        );
        Assert.Contains(fixture.BackendAddress, reader.GetString(3));
        // ProxyLogStore persists only the ProxyResponse half, so live rows link ResponseMetaId;
        // RequestMetaId is populated when backfilling legacy paired meta entries.
        Assert.False(reader.IsDBNull(5), "ResponseMetaId must be linked.");
        Assert.Contains("smoke-ok", reader.GetString(6));
        // Incident-correlation fields are persisted with the completed batch — no synchronous
        // in-flight SQLite insert on the proxy hot path.
        Assert.False(reader.IsDBNull(7), "StartedAt must be recorded.");
        Assert.False(reader.IsDBNull(8), "ConfigVersion must be recorded.");
        Assert.False(reader.IsDBNull(9), "InstanceId must be recorded.");
        Assert.False(await reader.ReadAsync(), "Started and completed events must share one row.");

        // Stage timings travel with the in-memory LogEntry so a slow call can be attributed
        // to gateway-side capture vs downstream forwarding.
        var store = fixture.Services.GetRequiredService<IProxyLogStore>();
        var entry = store.GetRecent(200).Entries.First(e => e.TraceId == traceId);
        Assert.NotNull(entry.CaptureMs);
        Assert.NotNull(entry.ProxyMs);
        Assert.True(entry.ProxyMs >= 0);
    }

    [Fact]
    public async Task Downstream_error_and_gateway_timeout_are_distinguishable()
    {
        var downstream = await fixture.Client.GetAsync("/api/status/500");
        Assert.Equal(HttpStatusCode.InternalServerError, downstream.StatusCode);
        Assert.Equal("smoke-backend", downstream.Headers.GetValues("X-Downstream").Single());
        Assert.Equal("downstream-error-500", await downstream.Content.ReadAsStringAsync());

        var downstreamRow = await AssertHistoryRowAsync("/api/status/500", 500, "smoke-status");
        Assert.True(
            downstreamRow.TryGetProperty("gatewayError", out var downErr)
                && (
                    downErr.ValueKind == JsonValueKind.Null
                    || string.IsNullOrEmpty(downErr.GetString())
                ),
            "Downstream 500 must not be mislabelled as a gateway error."
        );

        var gateway = await fixture.Client.GetAsync("/api/slow");
        Assert.Equal(HttpStatusCode.GatewayTimeout, gateway.StatusCode);

        var gatewayRow = await GatewaySmokeFixture.WaitUntilJsonAsync(
            async () =>
            {
                var data = await fixture.GetHistoryAsync(
                    "routeId=smoke-slow&statusCode=504&windowHours=1"
                );
                var items = data.GetProperty("items");
                if (items.GetArrayLength() == 0)
                    return null;
                var row = items[0];
                var err = row.TryGetProperty("gatewayError", out var e) ? e.GetString() : null;
                return string.IsNullOrWhiteSpace(err) ? null : row.Clone();
            },
            reason: "504 gateway timeout row with GatewayError"
        );
        Assert.Equal(504, gatewayRow.GetProperty("statusCode").GetInt32());
        Assert.False(
            string.IsNullOrWhiteSpace(gatewayRow.GetProperty("gatewayError").GetString()),
            "Gateway timeout must record a GatewayError so operators can tell it from downstream errors."
        );
    }

    [Fact]
    public async Task History_filter_options_FTS5_Chinese_and_short_keyword_fallback()
    {
        var cnResponse = await fixture.Client.GetAsync(
            "/api/cn/" + Uri.EscapeDataString("中文路径") + "?tag=信号"
        );
        Assert.Equal(HttpStatusCode.OK, cnResponse.StatusCode);

        var optionsData = await GatewaySmokeFixture.WaitUntilJsonAsync(
            async () =>
            {
                var response = await fixture.Client.GetAsync(
                    $"/{GatewaySmokeFixture.DashboardPrefix}/api/logs/filter-options"
                );
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var data = doc.RootElement.GetProperty("data");
                var hasCluster = data.GetProperty("clusterIds")
                    .EnumerateArray()
                    .Any(x => x.GetString() == "smoke-cluster");
                var hasRoute = data.GetProperty("routeIds")
                    .EnumerateArray()
                    .Any(x => x.GetString() == "smoke-cn");
                var hasStatus = data.GetProperty("statusCodes")
                    .EnumerateArray()
                    .Any(x => x.GetInt32() == 200);
                return hasCluster && hasRoute && hasStatus ? data.Clone() : null;
            },
            reason: "completed filter options for the Chinese route"
        );
        Assert.Contains(
            "smoke-cn",
            optionsData
                .GetProperty("routeIds")
                .EnumerateArray()
                .Select(x => x.GetString())
                .ToArray()
        );
        Assert.Contains(
            200,
            optionsData
                .GetProperty("statusCodes")
                .EnumerateArray()
                .Select(x => x.GetInt32())
                .ToArray()
        );

        // >= 3 chars: FTS5 trigram index, must match Chinese substrings and query strings.
        var fts = await fixture.GetHistoryAsync(
            "keyword=" + Uri.EscapeDataString("中文路径") + "&windowHours=1"
        );
        Assert.True(
            fts.GetProperty("totalCount").GetInt32() >= 1,
            "FTS5 trigram must find Chinese paths."
        );

        var ftsAscii = await fixture.GetHistoryAsync("keyword=smoke-cluster&windowHours=1");
        Assert.True(
            ftsAscii.GetProperty("totalCount").GetInt32() >= 1,
            "FTS5 trigram must find ASCII substrings."
        );

        // < 3 chars: LIKE fallback.
        var like = await fixture.GetHistoryAsync("keyword=cn&windowHours=1");
        Assert.True(
            like.GetProperty("totalCount").GetInt32() >= 1,
            "Short keyword must fall back to LIKE."
        );

        // Exact status / cluster / route dropdown filters.
        var filtered = await fixture.GetHistoryAsync(
            "clusterId=smoke-cluster&routeId=smoke-cn&statusCode=200&windowHours=1"
        );
        Assert.True(filtered.GetProperty("totalCount").GetInt32() >= 1);
        Assert.All(filtered.GetProperty("items").EnumerateArray(), item =>
        {
            Assert.Equal(200, item.GetProperty("statusCode").GetInt32());
            Assert.Equal("smoke-cn", item.GetProperty("routeId").GetString());
            Assert.Equal("smoke-cluster", item.GetProperty("clusterId").GetString());
        });
    }

    [Fact]
    public async Task Batch_bind_multiple_capabilities_over_dashboard_api()
    {
        var pluginsResponse = await fixture.Client.GetAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/plugin-bindings/plugins"
        );
        Assert.Equal(HttpStatusCode.OK, pluginsResponse.StatusCode);
        using var pluginsDoc = JsonDocument.Parse(
            await pluginsResponse.Content.ReadAsStringAsync()
        );
        var candidates = pluginsDoc
            .RootElement.GetProperty("data")
            .EnumerateArray()
            .Where(p =>
                p.GetProperty("enabled").GetBoolean()
                && p.GetProperty("scopes").EnumerateArray().Any(s => s.GetString() == "Cluster")
                && p.GetProperty("schemas").GetArrayLength() > 0
                && p.GetProperty("pluginId").GetString() != "service-discovery"
            )
            .Select(p => p.GetProperty("pluginId").GetString()!)
            .Take(2)
            .ToArray();
        Assert.True(candidates.Length >= 2, "Expected at least two cluster-capable plugins.");

        var payload = new
        {
            scope = "Cluster",
            scopeIds = new[] { "smoke-bind-cluster" },
            overwriteExisting = true,
            bindings = candidates
                .Select(id => new
                {
                    pluginId = id,
                    configJson = "{}",
                    enabled = true,
                    schemaVersion = 1,
                    order = 0,
                })
                .ToArray(),
        };

        var response = await fixture.Client.PostAsJsonAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/plugin-bindings/batch-create-multi",
            payload
        );
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(200, doc.RootElement.GetProperty("code").GetInt32());
        var created = doc.RootElement.GetProperty("data").GetProperty("items");
        Assert.Equal(2, created.GetArrayLength());
    }

    [Fact]
    public async Task Error_type_filter_splits_gateway_and_downstream()
    {
        var downstream = await fixture.Client.GetAsync("/api/status/500");
        Assert.Equal(HttpStatusCode.InternalServerError, downstream.StatusCode);
        var timeout = await fixture.Client.GetAsync("/api/slow");
        Assert.Equal(HttpStatusCode.GatewayTimeout, timeout.StatusCode);

        // Wait until both rows exist, then confirm the shared taxonomy filter.
        await AssertHistoryRowAsync("/api/status/500", 500, "smoke-status");
        await GatewaySmokeFixture.WaitUntilJsonAsync(
            async () =>
            {
                var data = await fixture.GetHistoryAsync(
                    "routeId=smoke-slow&statusCode=504&windowHours=1"
                );
                return data.GetProperty("items").GetArrayLength() > 0 ? data : null;
            },
            reason: "504 row for error taxonomy filter"
        );

        var downstreamOnly = await fixture.GetHistoryAsync(
            "routeId=smoke-status&errorType=downstream&windowHours=1"
        );
        var downstreamItems = downstreamOnly.GetProperty("items");
        Assert.True(downstreamItems.GetArrayLength() > 0);
        Assert.All(downstreamItems.EnumerateArray(), item =>
            Assert.Equal(500, item.GetProperty("statusCode").GetInt32())
        );

        var gatewayForStatusRoute = await fixture.GetHistoryAsync(
            "routeId=smoke-status&errorType=gateway&windowHours=1"
        );
        Assert.Equal(0, gatewayForStatusRoute.GetProperty("totalCount").GetInt32());

        var gatewayOnly = await fixture.GetHistoryAsync(
            "routeId=smoke-slow&errorType=gateway&windowHours=1"
        );
        Assert.True(gatewayOnly.GetProperty("items").GetArrayLength() > 0);
        Assert.All(gatewayOnly.GetProperty("items").EnumerateArray(), item =>
            Assert.Equal(504, item.GetProperty("statusCode").GetInt32())
        );
    }

    [Fact]
    public async Task Archive_captures_snapshot_and_survives_filter_recheck()
    {
        var gateway = await fixture.Client.GetAsync("/api/slow");
        Assert.Equal(HttpStatusCode.GatewayTimeout, gateway.StatusCode);
        await GatewaySmokeFixture.WaitUntilJsonAsync(
            async () =>
            {
                var data = await fixture.GetHistoryAsync(
                    "routeId=smoke-slow&errorType=gateway&windowHours=1"
                );
                return data.GetProperty("items").GetArrayLength() > 0 ? data : null;
            },
            reason: "gateway error row before archiving"
        );

        var create = await fixture.Client.PostAsJsonAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/archives",
            new
            {
                title = "smoke gateway timeout scene",
                severity = "high",
                rootCause = "downstream too slow",
                notes = "captured by smoke test",
                path = "/api/slow",
                filter = new
                {
                    routeId = "smoke-slow",
                    errorType = "gateway",
                    windowHours = 1,
                },
            }
        );
        var createBody = await create.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var createDoc = JsonDocument.Parse(createBody);
        Assert.Equal(200, createDoc.RootElement.GetProperty("code").GetInt32());
        var archive = createDoc.RootElement.GetProperty("data");
        var id = archive.GetProperty("id").GetInt64();
        Assert.True(id > 0);

        var snapshot = archive.GetProperty("snapshot");
        Assert.True(snapshot.GetProperty("totalCount").GetInt32() >= 1);
        Assert.True(snapshot.GetProperty("gatewayErrorCount").GetInt32() >= 1);
        Assert.Equal(0, snapshot.GetProperty("downstreamErrorCount").GetInt32());
        Assert.True(snapshot.GetProperty("samples").GetArrayLength() >= 1);
        Assert.False(
            string.IsNullOrWhiteSpace(
                snapshot.GetProperty("samples")[0].GetProperty("traceId").GetString()
            )
        );

        var recheck = await fixture.Client.PostAsJsonAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/archives/{id}/recheck",
            new { }
        );
        Assert.Equal(HttpStatusCode.OK, recheck.StatusCode);
        using var recheckDoc = JsonDocument.Parse(await recheck.Content.ReadAsStringAsync());
        var rechecked = recheckDoc.RootElement.GetProperty("data");
        Assert.True(
            rechecked.GetProperty("recheck").GetProperty("gatewayErrorCount").GetInt32() >= 1
        );

        var list = await fixture.Client.GetAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/archives?keyword=smoke"
        );
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Contains(listDoc.RootElement.GetProperty("data").EnumerateArray(), a =>
            a.GetProperty("id").GetInt64() == id
        );

        var export = await fixture.Client.GetAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/archives/{id}/export?format=markdown"
        );
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var markdown = await export.Content.ReadAsStringAsync();
        Assert.Contains("smoke gateway timeout scene", markdown);
        Assert.Contains("网关错误", markdown);

        var delete = await fixture.Client.DeleteAsync(
            $"/{GatewaySmokeFixture.DashboardPrefix}/api/archives/{id}"
        );
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
    }

    private async Task<JsonElement> AssertHistoryRowAsync(
        string upstreamPath,
        int statusCode,
        string routeId
    )
    {
        return await GatewaySmokeFixture.WaitUntilJsonAsync(
            async () =>
            {
                var data = await fixture.GetHistoryAsync(
                    $"routeId={Uri.EscapeDataString(routeId)}"
                        + $"&statusCode={statusCode}"
                        + "&windowHours=1"
                );
                var items = data.GetProperty("items");
                foreach (var item in items.EnumerateArray())
                {
                    if (item.GetProperty("upstreamPath").GetString() == upstreamPath)
                        return item.Clone();
                }
                return null;
            },
            reason: $"completed history row for {upstreamPath} ({statusCode})"
        );
    }
}
