using Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Path template collapsing is the basis of endpoint identity in the monitor pages.
/// Two concrete paths hitting the same route must become one endpoint, while two
/// unrelated paths must never be merged into a template that did not match them.
/// </summary>
public class EndpointPathNormalizerTests
{
    [Theory]
    [InlineData("/api/orders/123", "/api/orders/{id}", "/api/orders/{id}")]
    [InlineData("/api/orders/123?from=app&page=1", "/api/orders/{id}", "/api/orders/{id}")]
    [InlineData(
        "/api/v1/orders/123/detail",
        "/api/{version}/orders/{id}/{action}",
        "/api/{version}/orders/{id}/{action}"
    )]
    [InlineData("/files/a/b/c.txt", "/files/{**path}", "/files/{**path}")]
    [InlineData("/api/orders/", "/api/orders/{id}", "/api/orders/{id}")]
    public void Concrete_path_collapses_to_route_template(
        string path,
        string pattern,
        string expected
    )
    {
        Assert.Equal(expected, EndpointPathNormalizer.Normalize(path, pattern));
    }

    [Theory]
    [InlineData("/other/123", "/api/{id}")]
    [InlineData("/api/orders/123/extra", "/api/orders/{id}")]
    public void Non_matching_pattern_keeps_the_concrete_path(string path, string pattern)
    {
        Assert.Equal(path, EndpointPathNormalizer.Normalize(path, pattern));
    }

    [Fact]
    public void Missing_pattern_keeps_path_without_query_string()
    {
        Assert.Equal(
            "/api/orders/123",
            EndpointPathNormalizer.Normalize("/api/orders/123?x=1", null)
        );
    }

    [Fact]
    public void Empty_path_is_labelled_instead_of_throwing()
    {
        Assert.Equal("(unknown)", EndpointPathNormalizer.Normalize(null, "/api/{id}"));
    }

    [Fact]
    public void Two_concrete_paths_share_one_template()
    {
        Assert.Equal(
            EndpointPathNormalizer.Normalize("/api/orders/1", "/api/orders/{id}"),
            EndpointPathNormalizer.Normalize("/api/orders/2", "/api/orders/{id}")
        );
    }
}
