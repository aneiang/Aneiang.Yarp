using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Browsers scope cookies by host, not port. Two gateways on the same host need distinct
/// cookie names to keep their sessions independent — this covers that contract.
/// </summary>
public class DashboardCookieNameTests
{
    private const string Secret = "cookie-name-test-secret-not-used-elsewhere";

    [Theory]
    [InlineData(null, "dashboard_token")]
    [InlineData("", "dashboard_token")]
    [InlineData("   ", "dashboard_token")]
    [InlineData("  gateway_b_token  ", "gateway_b_token")]
    [InlineData("dashboard_token_b", "dashboard_token_b")]
    public void Effective_cookie_name_falls_back_to_default_when_blank(
        string? configured,
        string expected
    )
    {
        var auth = new DashboardAuthOptions();
        if (configured is not null)
            auth.CookieName = configured;

        Assert.Equal(expected, auth.EffectiveCookieName);
    }

    [Fact]
    public async Task Custom_cookie_name_ignores_the_default_cookie()
    {
        var options = JwtOptions("gateway_b_token");
        var service = Build(options);
        var token = DashboardJwtHelper.GenerateToken("alice", Secret, DashboardRole.Operator);

        var foreign = WithCookie("dashboard_token", token);
        Assert.False(await service.IsAuthorizedAsync(foreign));
        Assert.Equal("unknown", service.ResolvePrincipal(foreign).Username);

        var own = WithCookie("gateway_b_token", token);
        Assert.True(await service.IsAuthorizedAsync(own));
        var principal = service.ResolvePrincipal(own);
        Assert.Equal("alice", principal.Username);
        Assert.Equal(DashboardRole.Operator, principal.Role);
    }

    [Fact]
    public async Task Default_cookie_name_still_works_without_configuration()
    {
        var service = Build(JwtOptions(null));
        var token = DashboardJwtHelper.GenerateToken("bob", Secret, DashboardRole.Admin);

        var context = WithCookie("dashboard_token", token);

        Assert.True(await service.IsAuthorizedAsync(context));
        Assert.Equal("bob", service.ResolvePrincipal(context).Username);
    }

    [Fact]
    public async Task Authorization_header_is_independent_of_cookie_name()
    {
        var service = Build(JwtOptions("gateway_b_token"));
        var token = DashboardJwtHelper.GenerateToken("carol", Secret, DashboardRole.Viewer);

        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";

        Assert.True(await service.IsAuthorizedAsync(context));
        Assert.Equal("carol", service.ResolvePrincipal(context).Username);
    }

    private static DashboardOptions JwtOptions(string? cookieName)
    {
        var options = new DashboardOptions();
        options.Auth.AuthMode = DashboardAuthMode.CustomJwt;
        options.Auth.JwtSecret = Secret;
        if (cookieName is not null)
            options.Auth.CookieName = cookieName;
        return options;
    }

    private static DefaultHttpContext WithCookie(string name, string value)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{name}={value}";
        return context;
    }

    private static DashboardAuthorizationService Build(DashboardOptions options) =>
        new(
            Options.Create(options),
            new DashboardTokenRevocationStore(),
            new DashboardCredentialStore(NullLogger<DashboardCredentialStore>.Instance),
            NullLogger<DashboardAuthorizationService>.Instance
        );
}
