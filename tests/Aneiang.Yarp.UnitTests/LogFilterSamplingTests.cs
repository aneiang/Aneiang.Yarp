using Aneiang.Yarp.Plugin.ProxyLog;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Lock down the sampling semantics of the proxy log hot path. The important contract:
/// random sampling may drop normal traffic, but never incident evidence (5xx / slow calls),
/// and MinLogLevel / errors-only rules are actually applied after the response.
/// </summary>
public class LogFilterSamplingTests
{
    private static LogFilter BuildFilter(
        bool samplingEnabled = false,
        double samplingRate = 1.0,
        bool errorsOnly = false,
        string minLevel = "Debug"
    )
    {
        var options = new ProxyLogPluginOptions
        {
            EnableLogSampling = samplingEnabled,
            LogSamplingRate = samplingRate,
            LogErrorsOnly = errorsOnly,
            MinLogLevel = minLevel,
        };
        var settings = new ProxyLogRuntimeSettings(Options.Create(options));
        var sampler = new LogSampler(settings);
        return new LogFilter(Options.Create(options), settings, sampler);
    }

    private static DefaultHttpContext Context(int statusCode)
    {
        var context = new DefaultHttpContext();
        context.Response.StatusCode = statusCode;
        return context;
    }

    [Fact]
    public void ShouldLog_5xx_AlwaysKeptEvenWhenUnsampled()
    {
        var filter = BuildFilter(samplingEnabled: true, samplingRate: 0.0);
        var context = Context(503);
        context.Items["__aneiang_proxy_log_sampled"] = false;

        Assert.True(filter.ShouldLog(context, null, 12));
    }

    [Fact]
    public void ShouldLog_SlowRequest_AlwaysKeptEvenWhenUnsampled()
    {
        var filter = BuildFilter(samplingEnabled: true, samplingRate: 0.0);
        var context = Context(200);
        context.Items["__aneiang_proxy_log_sampled"] = false;

        Assert.True(filter.ShouldLog(context, null, 1001));
    }

    [Fact]
    public void ShouldLog_NormalRequest_UsesCachedSamplingDecision()
    {
        var filter = BuildFilter(samplingEnabled: true, samplingRate: 0.5);

        var sampled = Context(200);
        sampled.Items["__aneiang_proxy_log_sampled"] = true;
        Assert.True(filter.ShouldLog(sampled, null, 5));

        var dropped = Context(200);
        dropped.Items["__aneiang_proxy_log_sampled"] = false;
        Assert.False(filter.ShouldLog(dropped, null, 5));
    }

    [Fact]
    public void ShouldLog_MinLogLevel_IsAppliedAfterResponse()
    {
        // Warning threshold: a 200 (level 1) is filtered out, a 404 (level 2) passes.
        var filter = BuildFilter(minLevel: "Warning");

        Assert.False(filter.ShouldLog(Context(200), null));
        Assert.True(filter.ShouldLog(Context(404), null));
    }

    [Fact]
    public void ShouldLog_ErrorsOnly_IsAppliedAfterResponse()
    {
        var filter = BuildFilter(errorsOnly: true);

        Assert.False(filter.ShouldLog(Context(200), null));
        Assert.True(filter.ShouldLog(Context(404), null));
    }

    [Fact]
    public void ShouldLog_WithoutCachedDecision_FallsBackToSampler()
    {
        // 100% sampling: no cache present should still include the request.
        var filter = BuildFilter(samplingEnabled: true, samplingRate: 1.0);
        Assert.True(filter.ShouldLog(Context(200), null));

        // 0% sampling: no cache present should drop it.
        var none = BuildFilter(samplingEnabled: true, samplingRate: 0.0);
        Assert.False(none.ShouldLog(Context(200), null));
    }
}
