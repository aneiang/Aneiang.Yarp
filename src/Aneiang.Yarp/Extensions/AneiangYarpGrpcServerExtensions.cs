using Aneiang.Yarp.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Aneiang.Yarp.Extensions;

/// <summary>
/// Opt-in registration for the gRPC gateway-registry endpoint.
/// Call <see cref="AddAneiangYarpGrpcServer"/> in Program.cs and map the endpoint with
/// <c>app.MapAneiangYarpGrpc()</c>. Hosts that only use the REST registration API do not
/// need either call.
/// </summary>
public static class AneiangYarpGrpcServerExtensions
{
    /// <summary>
    /// Registers the gRPC server and its authentication interceptor.
    /// Must be paired with <c>app.MapAneiangYarpGrpc()</c> to expose the endpoint.
    /// </summary>
    public static IServiceCollection AddAneiangYarpGrpcServer(this IServiceCollection services)
    {
        services.AddGrpc(options => options.Interceptors.Add<GrpcAuthInterceptor>());
        services.AddSingleton<GrpcAuthInterceptor>();
        return services;
    }
}
