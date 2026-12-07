using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Autofac.Extensions.DependencyInjection;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using AspNetDebugDashboard.Extensions;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AspNetDebugDashboard.Tests;

// The real middleware, storage and /_debug API on a TestServer, with the app's own caches
// registered the way a user would.
public class CacheEndToEndTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        DebugContext.Current.Value = null;
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = Directory.GetCurrentDirectory() });
        b.WebHost.UseTestServer();
        b.Services.AddDebugDashboard(o => o.DatabasePath = $":memory:{Guid.NewGuid()}");
        b.Services.AddMemoryCache();
        // built by a factory so it's not the stock MemoryDistributedCache registration, which
        // is left alone while a HybridCache is registered
        b.Services.AddSingleton<IDistributedCache>(_ => new MemoryDistributedCache(Microsoft.Extensions.Options.Options.Create(new MemoryDistributedCacheOptions())));
        b.Services.AddHybridCache();
        b.Services.AddDebugDashboardCache();

        _app = b.Build();
        _app.UseRouting();
        _app.UseDebugDashboard();
        _app.MapGet("/cached", async (IMemoryCache mem, IDistributedCache dist, HybridCache hybrid) =>
        {
            mem.GetOrCreate("greeting", _ => "hi");
            await dist.SetStringAsync("d1", "x");
            await dist.GetStringAsync("d1");
            await hybrid.GetOrCreateAsync("h1", _ => ValueTask.FromResult(1));
            return "ok";
        });
        _app.MapGet("/plain", () => "ok");
        _app.MapControllers();
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        // stopping is what unhooks the global HttpClient and activity listeners
        await _app.StopAsync();
        await _app.DisposeAsync();
        DebugDump.Detach();
        Capture.SqlCapture.Detach();
    }

    private async Task<JsonElement> Stored(string path)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000)
        {
            var list = await _http.GetFromJsonAsync<JsonElement>("/_debug/api/requests?pageSize=50");
            foreach (var r in list.GetProperty("items").EnumerateArray())
                if (r.GetProperty("path").GetString() == path)
                    return await _http.GetFromJsonAsync<JsonElement>("/_debug/api/requests/" + r.GetProperty("id").GetString());
            await Task.Delay(25);
        }
        throw new TimeoutException("request not stored");
    }

    [Fact]
    public async Task A_request_carries_its_cache_operations_in_the_stored_document()
    {
        (await _http.GetStringAsync("/cached")).Should().Be("ok");

        var req = await Stored("/cached");
        var ops = req.GetProperty("cacheOperations").EnumerateArray().ToList();
        var expected = new List<string> { "memory:get:greeting", "memory:set:greeting", "distributed:set:d1", "distributed:get:d1" };
#if NET9_0_OR_GREATER
        expected.Add("hybrid:get-or-create:h1");   // net8 doesn't capture HybridCache, and its L1 calls stay out of the list
#endif
        ops.Select(o => o.GetProperty("cache").GetString() + ":" + o.GetProperty("operation").GetString() + ":" + o.GetProperty("key").GetString())
            .Should().Equal(expected);
        ops[0].GetProperty("hit").GetBoolean().Should().BeFalse();
        ops[3].GetProperty("hit").GetBoolean().Should().BeTrue();
        ops[1].GetProperty("hit").ValueKind.Should().Be(JsonValueKind.Null);
        ops[2].GetProperty("provider").GetString().Should().Be("memory");
        ops.Should().OnlyContain(o => o.GetProperty("durationMs").GetDouble() >= 0 && o.GetProperty("startOffsetMs").GetDouble() >= 0);
        ops.Select(o => o.GetProperty("startOffsetMs").GetDouble()).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task A_request_with_no_cache_use_has_an_empty_list()
    {
        await _http.GetStringAsync("/plain");
        var req = await Stored("/plain");
        req.GetProperty("cacheOperations").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task The_dashboards_own_api_calls_leave_no_cache_entries_behind()
    {
        await _http.GetStringAsync("/plain");
        await Stored("/plain");
        var list = await _http.GetFromJsonAsync<JsonElement>("/_debug/api/requests?pageSize=50");
        list.GetProperty("items").EnumerateArray().Should().NotContain(r => r.GetProperty("path").GetString()!.StartsWith("/_debug"));
    }
}
