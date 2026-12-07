![ASP.NET Debug Dashboard](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/banner.png)

# ASP.NET Debug Dashboard

[![CI](https://github.com/eladser/AspNetDebugDashboard/actions/workflows/ci.yml/badge.svg)](https://github.com/eladser/AspNetDebugDashboard/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/AspNetDebugDashboard.svg)](https://www.nuget.org/packages/AspNetDebugDashboard/)
[![Downloads](https://img.shields.io/nuget/dt/AspNetDebugDashboard.svg)](https://www.nuget.org/packages/AspNetDebugDashboard/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![Ko-fi](https://img.shields.io/badge/Ko--fi-support-ff5e5b?logo=kofi&logoColor=white)](https://ko-fi.com/eladser)

Request, SQL query, outgoing HTTP, log, and exception capture for ASP.NET Core, viewable in a dashboard at `/_debug`, and the hub of a small suite of local-first dev tools. Think Laravel Telescope, but for .NET.

Everything is stored locally in a LiteDB file. The dashboard ships inside the package as a single self-contained page, so there are no CDN dependencies and it works offline.

![Demo](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/demo.gif)

## Timeline

Open a request and the first tab shows where its time went. Every SQL query, outgoing HTTP call, cache call, log, and dump sits on one time axis, ordered by when it started, under a line like `SQL 41 ms · HTTP 120 ms · app 18 ms of 160 ms`. A query that runs three or more times in the request is highlighted and counted (`×18`), so an N+1 is hard to miss. Queries that differ only in their values count as the same query, so `WHERE id = 1` and `WHERE id = 2` add up, and so do `IN` lists of any length. Slow queries are flagged, and an unhandled exception is marked at the end of the request. Hover a bar for the SQL text, URL, or message; click it to open the entry.

![Timeline](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/timeline.png)

There's nothing to set up: offsets are recorded for anything captured while the request is in flight. SQL bars cover the command itself, up to when EF Core gets the data reader back, not the time spent reading rows. Outgoing calls end when the response headers arrive. Requests captured before 2.5 have no offsets and open on Summary.

### Replay

The **Replay** button next to copy-as-cURL sends the request again from the dashboard, with the method, path, headers, and body filled in from the capture. Edit any of them, send, and the panel puts the original and the replay side by side: status, duration, SQL queries, and outgoing calls, with the differences colored. From there you can open the replay on its own timeline. Replays are marked in the request list and link back to the original.

![Replay](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/replay.png)

Redacted values (`***`) and headers that were never captured (`Authorization` and the rest of `ExcludedHeaders`) have to be filled in by hand before sending. The panel says when that applies; the full list of limits is in [TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md#replay-doesnt-match-the-original-request).

The sample app's `GET /api/orders/report` is set up for trying both: it runs one query per order and waits on a 300 ms outgoing call. Replay it with `?batched=true` to see the fixed version.

## The suite

The dashboard is the hub of a set of local-first dev tools that follow the same recipe: install a package, get a self-contained page at a `/_*` route, no extra infrastructure. Each works on its own, and when more than one is installed they share a sidebar so you can move between them.

![Suite](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/suite-demo.gif)

| Package | NuGet | Route | What it does |
| --- | --- | --- | --- |
| [AspNetDebugDashboard](src/AspNetDebugDashboard/) | [![NuGet](https://img.shields.io/nuget/v/AspNetDebugDashboard.svg)](https://www.nuget.org/packages/AspNetDebugDashboard/) | `/_debug` | Request, SQL, outgoing HTTP, log, exception, and dump capture (this package). |
| [AspNetMailbox](src/AspNetMailbox/) | [![NuGet](https://img.shields.io/nuget/v/AspNetMailbox.svg)](https://www.nuget.org/packages/AspNetMailbox/) | `/_mailbox` | Captures outbound email in-process and previews it (HTML, text, headers, attachments). No mail server. |
| [AspNetFlags](src/AspNetFlags/) | [![NuGet](https://img.shields.io/nuget/v/AspNetFlags.svg)](https://www.nuget.org/packages/AspNetFlags/) | `/_flags` | Feature flags with a toggle UI. Flags appear the first time your code checks them. |
| [AspNetJobs](src/AspNetJobs/) | [![NuGet](https://img.shields.io/nuget/v/AspNetJobs.svg)](https://www.nuget.org/packages/AspNetJobs/) | `/_jobs` | Background jobs that run in-process, with a live inspector showing status, timing, and stack traces. |
| [AspNetVitals](src/AspNetVitals/) | [![NuGet](https://img.shields.io/nuget/v/AspNetVitals.svg)](https://www.nuget.org/packages/AspNetVitals/) | `/_vitals` | Live memory, GC, threads, uptime, and your registered health checks on one page. |
| [AspNetDebugDashboard.Aspire](src/AspNetDebugDashboard.Aspire/) | [![NuGet](https://img.shields.io/nuget/v/AspNetDebugDashboard.Aspire.svg)](https://www.nuget.org/packages/AspNetDebugDashboard.Aspire/) | AppHost | Adds a "Debug dashboard" link to your service in the Aspire dashboard. .NET 10 and Aspire 17. |

There's also [AspNetDebugDashboard.Mcp](https://www.nuget.org/packages/AspNetDebugDashboard.Mcp/) to expose all of it to an AI agent over MCP. Install only what you want; nothing else is pulled in.

## Install

```bash
dotnet add package AspNetDebugDashboard
```

Or in the project file:

```xml
<PackageReference Include="AspNetDebugDashboard" Version="2.7.0" />
```

Or from the Package Manager Console in Visual Studio:

```powershell
Install-Package AspNetDebugDashboard
```

Works on .NET 8, 9, 10, and 11. No other setup files, schemas, or services needed. Storage is an embedded LiteDB database created on first run.

The packages are published on NuGet by [eladser1](https://www.nuget.org/profiles/eladser1).

## Setup

The minimum is two lines:

```csharp
using AspNetDebugDashboard.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDebugDashboard();          // 1. register services

var app = builder.Build();

app.UseDebugDashboard();                       // 2. add middleware (no-op outside Development)

app.MapControllers();
app.Run();
```

Run your app and open **`/_debug`**.

### Aspire

Running under an Aspire AppHost already works: the dashboard's address is logged at startup, and Aspire's console log view turns it into a link. To get a "Debug dashboard" link next to the service in the resource table instead, add the package to the AppHost project:

```bash
dotnet add package AspNetDebugDashboard.Aspire
```

```csharp
builder.AddProject<Projects.Api>("api").WithDebugDashboard();   // or .WithDebugDashboard("/dev/debug")
```

The link uses the https endpoint if the service has one, otherwise http. Needs Aspire 17 (.NET 10).

### Capture EF Core queries

Attach the interceptor when registering your context:

```csharp
builder.Services.AddDbContext<AppDbContext>((sp, options) =>
{
    options.UseSqlServer(connectionString);    // any relational provider
    options.AddDebugDashboard(sp);
});
```

Works with SQL Server, PostgreSQL, SQLite, MySQL, anything that goes through EF Core's relational pipeline. (`UseInMemoryDatabase` produces no SQL, so there's nothing to capture there.)

### Capture Dapper and raw ADO.NET

On SQL Server there's nothing to set up. SqlClient reports every command it runs, so Dapper queries and plain `SqlCommand`s show up next to EF Core's, with their parameters, timings, and the request that ran them. EF Core's own queries are still recorded once, by the interceptor. Turn it off with `CaptureAdoNet = false`.

Npgsql (PostgreSQL) and MySqlConnector work the same way with no setup. They report each command as a trace span, which the dashboard records with its text, duration, and error, attached to the request. Those spans carry no parameter values, and their duration includes reading the rows. Wrap the connection (below) when you want the parameters. Commands that run outside a request aren't captured on these two.

SQLite and other providers don't report their commands, so wrap the connection:

```csharp
using AspNetDebugDashboard;

using var conn = new NpgsqlConnection(connectionString).WithDebugDashboard();
var orders = await conn.QueryAsync<Order>("select * from orders where customer_id = @id", new { id });
```

`WithDebugDashboard()` returns the connection itself when the dashboard isn't active, so it costs nothing in Production. The wrapper is a plain `DbConnection`: code that casts it back to the provider's type (`NpgsqlConnection` for binary import, say) needs the original. Repeated queries get the same N+1 highlight as EF's:

![Dapper N+1 on the timeline](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/dapper-timeline.png)

That's the sample's `GET /api/orders/report-dapper`, one query per order. `?batched=true` runs the fixed version.

### Write your own log entries

Inject `IDebugLogger` anywhere:

```csharp
public class OrderService(IDebugLogger log)
{
    public async Task<Order> CreateAsync(CreateOrderRequest req)
    {
        await log.LogInfoAsync("Creating order", properties: new() { ["customerId"] = req.CustomerId });
        // LogWarningAsync, LogErrorAsync, LogSuccessAsync, or LogAsync(message, level)
    }
}
```

Or use the static logger where injection is awkward:

```csharp
await DebugLogger.InfoAsync("Cache warmed", tag: "startup");
```

Entries written during a request are attached to it, so the request detail shows the logs and queries it produced.

### Dump a value

`DebugDump.Dump` snapshots any object at the call site and shows it as a JSON tree in the Dumps tab, with the file and line it came from:

```csharp
using AspNetDebugDashboard;

var order = await orders.CreateAsync(req);
DebugDump.Dump(order, "created order");
```

It's a static call, so it works in code with no DI or `HttpContext`. Inside a request the dump is attached to that request. The snapshot is taken right away and cut off at `DumpMaxDepth` (6), `DumpMaxItems` (100 items or properties per level), and `DumpMaxSize` (64 KB). Cycles are marked rather than followed, and properties matching `RedactedBodyFields` show as `***`. When the dashboard isn't active (Production, by default) the call returns immediately and does nothing.

### Outgoing HTTP

Calls your app makes through `HttpClient` are captured with no setup. That covers `new HttpClient()`, `IHttpClientFactory`, and SDK clients built on top of them, since capture hooks the runtime's own diagnostic events rather than a handler you register. Each call records method, URL, status, timing, and headers, and links back to the inbound request that made it. `ExcludedHeaders` and `RedactedBodyFields` apply here too.

Bodies are off by default. Turn them on with `CaptureOutgoingHttpBodies = true` (capped at `MaxOutgoingBodySize`, 64 KB). Calls made outside a request, from a background service say, are skipped unless you set `CaptureUnattachedOutgoingHttp = true`.

### Cache operations

Add one line, after your own cache registrations:

```csharp
builder.Services.AddDebugDashboard();
builder.Services.AddStackExchangeRedisCache(o => o.Configuration = "localhost:6379");
builder.Services.AddHybridCache();
builder.Services.AddDebugDashboardCache();   // last
```

Every `IMemoryCache`, `IDistributedCache` (Redis, SQL Server, in-memory) and `HybridCache` call made inside a request is recorded on that request with its key, hit or miss, and duration. Order matters: `AddStackExchangeRedisCache` adds its registration on top of what's there, so a call made before it wraps nothing. If the dashboard is active and a cache was missed, it logs one warning at startup.

Gets, sets and removes are recorded, plus `GetOrCreateAsync` and tag removal on `HybridCache` (a get-or-create is a hit unless your factory ran). Keys are cut at 200 characters and each request keeps its first `MaxCacheEntriesPerRequest` (500) operations. Not recorded: non-string keys on `IMemoryCache` (that's EF Core's own model cache), `IDistributedCache.Refresh` (the session middleware calls it on every request), and anything outside a request. `HybridCache`'s own reads and writes against `IMemoryCache` and its L2 aren't listed again under memory or distributed.

SQL, logs and HTTP calls made inside a `HybridCache` factory stay on the request, so a miss shows the query it ran. Without `AddDebugDashboardCache()` they get lost whenever you pass a cancellation token, because `HybridCache` then runs the factory on the thread pool without the request's context.

![A HybridCache miss on the timeline, with the query its factory ran](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/cache-timeline.png)

On .NET 8 the memory and distributed caches are captured, but `HybridCache` isn't: wrapping it needs a package the dashboard doesn't reference. Its own calls still stay out of the list.

Nothing is wrapped when the dashboard is off (outside `AllowedEnvironments`, or `CaptureCache = false`), so production gets its own cache types back. While it's on, `IMemoryCache` resolves to a wrapper, so code that casts it to `MemoryCache` (to call `Compact`, say) gets null.

FusionCache needs no call. The dashboard listens to the activities it emits, so named caches show up with their name, and its internal `__fc:` keys are dropped. Turn all cache capture off with `CaptureCache = false`.

## The dashboard

| | |
|---|---|
| **Overview** | totals, error rate, status/method distribution, slowest requests and queries |
| **Performance** | req/min, avg, median, P95/P99, error rate, slowest endpoints (last hour) |
| **Requests** | sortable table with duration bars; detail has Timeline / Summary / Headers / Request / Response / SQL / HTTP / Cache / Logs / Dumps tabs, a **copy-as-cURL** button, and **Replay** to resend the request (edited or not) and compare the two |
| **Timeline** | first tab in request detail: SQL, outgoing HTTP, cache calls, logs, and dumps on one time axis, with SQL / HTTP / app time and repeated queries marked |
| **Queries** | full SQL with syntax highlighting, parameters, timing; slow queries flagged; an **N+1 warning** appears when one request runs the same query 3+ times; the request's SQL tab can group queries that differ only in their values into one row with a count and total time |
| **Outgoing** | HTTP calls your app made: method, URL, status, timing, request and response headers, bodies if enabled; failed-only and host filters |
| **Logs** | level, category, structured properties, stack traces |
| **Exceptions** | type, message, full stack trace, inner exceptions, the route that threw |
| **Dumps** | `DebugDump.Dump()` snapshots as collapsible JSON trees, with source file and line |

Lists update live as entries come in, over a server-sent event stream. If the stream can't connect it falls back to polling every 5 seconds (behind a proxy? see [TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md)). The **live** button in the header pauses it.

Global search (`Ctrl+K`) covers everything. Tables navigate from the keyboard: `j`/`k` rows, `Enter` open, `/` filter, `Esc` close. Queries, logs, and exceptions link back to their parent request.

![Overview](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/overview.png)

![Request detail](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/request-detail.png)

![Query detail](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/query-detail.png)

## Configuration

All options, with their defaults:

```csharp
builder.Services.AddDebugDashboard(options =>
{
    options.BasePath = "/_debug";              // dashboard route
    options.DatabasePath = "debug-dashboard.db";
    options.MaxEntries = 1000;                 // per entry type, oldest trimmed first
    options.LogRequestBodies = true;
    options.LogResponseBodies = false;
    options.MaxBodySize = 1024 * 1024;         // bodies above this are skipped
    options.SlowQueryThresholdMs = 1000;
    options.ExcludedPaths = new() { "/_debug", "/favicon.ico", "/robots.txt" };
    options.ExcludedHeaders = new() { "Authorization", "Cookie", "Set-Cookie", "X-Api-Key", "X-Auth-Token", "Proxy-Authorization" };
    options.RedactedBodyFields = new() { "password", "secret", "token", "apikey" }; // case-insensitive substring match on JSON and form field names
    options.AllowedEnvironments = new() { "Development" }; // "*" allows every environment
    options.AuthorizationFilter = null;        // Func<HttpContext, bool>, applied to UI + API
    options.RetentionPeriod = TimeSpan.FromDays(7);
    options.CleanupInterval = TimeSpan.FromHours(1);
    options.MaxDatabaseSize = 100 * 1024 * 1024; // oldest entries go first when the file grows past this
    options.EnableRealTimeUpdates = true;      // live updates over SSE; false means the UI polls
    options.CaptureOutgoingHttp = true;
    options.CaptureOutgoingHttpBodies = false;
    options.MaxOutgoingBodySize = 64 * 1024;
    options.CaptureUnattachedOutgoingHttp = false; // calls made outside a request
    options.CaptureAdoNet = true;              // Dapper and raw ADO.NET on SqlClient, Npgsql, MySqlConnector
    options.CaptureCache = true;               // memory, distributed, Hybrid and FusionCache operations
    options.MaxCacheEntriesPerRequest = 500;
    options.DumpMaxDepth = 6;
    options.DumpMaxItems = 100;
    options.DumpMaxSize = 64 * 1024;
    options.MaxDumpsPerRequest = 50;
});
```

Or bind from `appsettings.json`:

```json
{
  "DebugDashboard": {
    "MaxEntries": 2000,
    "LogResponseBodies": true,
    "SlowQueryThresholdMs": 500
  }
}
```

```csharp
builder.Services.Configure<DebugConfiguration>(builder.Configuration.GetSection("DebugDashboard"));
builder.Services.AddDebugDashboard();
```

The full reference is in [docs/CONFIGURATION.md](docs/CONFIGURATION.md).

## OpenTelemetry

Captured requests and queries are also emitted as spans on an `ActivitySource` named `AspNetDebugDashboard`. Add that source to your tracer and they flow to Aspire, Jaeger, or any OTLP backend, alongside what the dashboard stores locally:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddSource("AspNetDebugDashboard")
        .AddOtlpExporter());
```

The spans carry the request id, status, SQL text, and timing. They cost nothing until you add the source (no listener, no span), so the default is fine to leave on. Set `EmitActivities = false` to turn it off entirely. Outgoing HTTP calls don't get spans of their own here, because `System.Net.Http` already emits them. Details in [docs/OPENTELEMETRY.md](docs/OPENTELEMETRY.md).

## MCP server for AI agents

[![NuGet](https://img.shields.io/nuget/v/AspNetDebugDashboard.Mcp.svg?label=AspNetDebugDashboard.Mcp)](https://www.nuget.org/packages/AspNetDebugDashboard.Mcp/)
[![Downloads](https://img.shields.io/nuget/dt/AspNetDebugDashboard.Mcp.svg)](https://www.nuget.org/packages/AspNetDebugDashboard.Mcp/)

`AspNetDebugDashboard.Mcp` is a separate dotnet tool that exposes the captured data to a coding agent over MCP, so it can read recent requests, the SQL a request ran, outgoing HTTP calls, dumps, recent failures, and performance numbers while it works on your app. If you've installed the rest of the suite, it can also read your feature flags, background jobs, vitals, and captured mail.

```bash
dotnet tool install --global AspNetDebugDashboard.Mcp
```

```json
{
  "mcpServers": {
    "debug-dashboard": {
      "command": "aspnet-debug-mcp",
      "env": { "DEBUG_DASHBOARD_URL": "http://localhost:5000" }
    }
  }
}
```

Setup and the full tool list are in its [README](src/AspNetDebugDashboard.Mcp/README.md).

## Production

The dashboard's UI, API, and EF interceptor all check `IsEnabled` and the current environment against `AllowedEnvironments` (default: `Development` only) before doing anything, and they check it themselves rather than relying on `UseDebugDashboard()` being called a particular way. That holds even if `MapControllers()` is registered unconditionally, so requests outside an allowed environment get a 404 regardless of how the pipeline is wired.

If you want it on elsewhere (a staging box, say), opt in explicitly:

```csharp
app.UseDebugDashboard(forceEnable: true);
```

This enables the dashboard and adds the current environment to `AllowedEnvironments`. You can also set `AllowedEnvironments` directly in `AddDebugDashboard`, or use `"*"` to allow every environment.

If you enable it anywhere reachable from the internet, set `AuthorizationFilter` too:

```csharp
services.AddDebugDashboard(options =>
{
    options.AuthorizationFilter = ctx => ctx.User.IsInRole("Admin");
});
```

It runs on every dashboard UI and API request and returns 401 when it returns false. Without it, the dashboard has no auth of its own, and captured request bodies can contain anything your users send (though known password/secret/token/apikey fields are redacted by default; see `RedactedBodyFields`).

## REST API

The dashboard is a client of a plain JSON API you can also call directly:

| Endpoint | What it returns |
|---|---|
| `GET /_debug/api/stats` | totals and distributions |
| `GET /_debug/api/requests` | paged requests; supports `search`, `method`, `statusCode`, `isSuccessful`, `minExecutionTime`, `replayOf`, `sortBy`, `page` |
| `GET /_debug/api/queries` | paged SQL queries; supports `search`, `isSlowQuery`, `isSuccessful` |
| `GET /_debug/api/logs` | paged logs; supports `search`, `level` |
| `GET /_debug/api/exceptions` | paged exceptions |
| `GET /_debug/api/http-requests` | paged outgoing HTTP calls; supports `search`, `host`, `isSuccessful`, `requestId` |
| `GET /_debug/api/dumps` | paged dumps; supports `search`, `requestId` |
| `GET /_debug/api/stream` | server-sent events, one `entry` event per stored entry |
| `GET /_debug/api/performance` | last-hour metrics (P95/P99, error rate, slowest endpoints) |
| `GET /_debug/api/search?term=` | cross-type search |
| `GET /_debug/api/export` | everything as a JSON file |
| `POST /_debug/api/logs` | write a log entry over HTTP |
| `DELETE /_debug/api/clear` | wipe all captured data |

Full details in [docs/API.md](docs/API.md).

## Try it

The repo ships a sample app with endpoints for generating traffic, slow operations, and test exceptions:

```bash
git clone https://github.com/eladser/AspNetDebugDashboard
cd AspNetDebugDashboard
dotnet run --project samples/SampleApp --urls http://localhost:5000
# hit a few endpoints, then open http://localhost:5000/_debug
curl http://localhost:5000/api/products
curl http://localhost:5000/api/products/slow-operation
curl http://localhost:5000/api/products/test-error
curl http://localhost:5000/api/externalapi/zen     # outgoing call to api.github.com
curl http://localhost:5000/api/orders/report       # N+1 queries and a slow outgoing call
```

`POST /api/orders` calls `DebugDump.Dump` on the order it creates. `GET /api/orders/report` loads each order's items with a separate query and then calls a local endpoint that takes 300 ms; open it on the Timeline, then replay it with `?batched=true` for the version that loads the items in one query and reuses the last result of that call. The sample adds about 4 ms to every SQL command ([LatencyInterceptor](samples/SampleApp/Data/LatencyInterceptor.cs)) so SQLite, which runs in-process, behaves like a database server over the network; that time comes from the sample, not the dashboard. The demo gif above is recorded against this app by [docs/capture-demo.mjs](docs/capture-demo.mjs).

## How the dashboard is built

The UI is a Vite + React app in [dashboard/](dashboard/), compiled to one HTML file with everything inlined and embedded into the assembly. To work on it:

```bash
cd dashboard
npm install
npm run dev    # proxies /_debug/api to localhost:5000 (run the sample app alongside)
npm run build  # writes src/AspNetDebugDashboard/wwwroot/index.html
```

See [CONTRIBUTING.md](CONTRIBUTING.md) for the full dev loop.

## Support

If this tool saves you some debugging time, you can [buy me a coffee](https://ko-fi.com/eladser).

## License

MIT. See [LICENSE](LICENSE).
