using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Xunit;

namespace AspNetDebugDashboard.Aspire.Tests;

public class DebugDashboardLinkTests
{
    class Svc(string name) : Resource(name), IResourceWithEndpoints { }

    static IResourceBuilder<Svc> Make(IDistributedApplicationBuilder b, params (string scheme, int port)[] eps)
    {
        var rb = b.AddResource(new Svc("api"));
        foreach (var (scheme, port) in eps)
        {
            var ann = new EndpointAnnotation(System.Net.Sockets.ProtocolType.Tcp, uriScheme: scheme, name: scheme);
            ann.AllocatedEndpoint = new AllocatedEndpoint(ann, "localhost", port);
            rb.Resource.Annotations.Add(ann);
        }
        return rb;
    }

    static async Task<List<ResourceUrlAnnotation>> Urls(IResourceBuilder<Svc> rb)
    {
        var urls = new List<ResourceUrlAnnotation>();
        var ctx = new ResourceUrlsCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), rb.Resource, urls);
        foreach (var cb in rb.Resource.Annotations.OfType<ResourceUrlsCallbackAnnotation>())
            await cb.Callback(ctx);
        return urls;
    }

    [Fact]
    public async Task Prefers_https_over_http()
    {
        var b = DistributedApplication.CreateBuilder();
        var rb = Make(b, ("http", 5000), ("https", 5001)).WithDebugDashboard();

        var url = (await Urls(rb)).Should().ContainSingle().Subject;

        url.Url.Should().Be("https://localhost:5001/_debug");
        url.DisplayText.Should().Be("Debug dashboard");
        url.DisplayLocation.Should().Be(UrlDisplayLocation.SummaryAndDetails);
    }

    [Fact]
    public async Task Falls_back_to_http()
    {
        var b = DistributedApplication.CreateBuilder();
        var rb = Make(b, ("http", 5000)).WithDebugDashboard();

        var url = (await Urls(rb)).Should().ContainSingle().Subject;

        url.Url.Should().Be("http://localhost:5000/_debug");
        url.DisplayText.Should().Be("Debug dashboard");
    }

    [Theory]
    [InlineData("/dev/debug")]
    [InlineData("dev/debug")]
    public async Task Uses_custom_path(string path)
    {
        var b = DistributedApplication.CreateBuilder();
        var rb = Make(b, ("https", 5001)).WithDebugDashboard(path);

        (await Urls(rb)).Should().ContainSingle().Which.Url.Should().Be("https://localhost:5001/dev/debug");
    }

    [Fact]
    public async Task Adds_nothing_without_endpoints()
    {
        var b = DistributedApplication.CreateBuilder();
        var rb = Make(b).WithDebugDashboard();

        (await Urls(rb)).Should().BeEmpty();
    }
}
