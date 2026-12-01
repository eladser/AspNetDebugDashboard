using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

public static class DebugDashboardExtensions
{
    /// <summary>
    /// Adds a "Debug dashboard" link to the resource in the Aspire dashboard. Points at the
    /// https endpoint when the resource has one, otherwise http.
    /// </summary>
    public static IResourceBuilder<T> WithDebugDashboard<T>(this IResourceBuilder<T> builder, string path = "/_debug")
        where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);
        var rel = "/" + (path ?? "").Trim().TrimStart('/');

        // WithUrlForEndpoint is per endpoint, so the https/http choice happens in the callback
        // once endpoints are allocated. WithUrl(relative) would rewrite the path of every URL.
        return builder.WithUrls(ctx =>
        {
            var ep = ctx.GetEndpoint("https");
            if (ep is not { Exists: true }) ep = ctx.GetEndpoint("http");

            var url = ep is { Exists: true } ? ep.Url : null;
            // an endpoint can be named "http" and still not serve http (a gRPC or tcp one, say)
            if (url is null || !(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) return;

            ctx.Urls.Add(new ResourceUrlAnnotation
            {
                Url = url.TrimEnd('/') + rel,
                DisplayText = "Debug dashboard",
                DisplayLocation = UrlDisplayLocation.SummaryAndDetails,
            });
        });
    }
}
