using AspNetDebugDashboard;
using AspNetDebugDashboard.Core.Services;
using AspNetDebugDashboard.Interceptors;
using AspNetDebugDashboard.Tests;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlClient;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using AspNetDebugDashboard.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

// No EnvironmentName here on purpose: WebApplicationFactory.WithWebHostBuilder(b => b.UseEnvironment(...))
// only has an effect if the entry point doesn't hardcode it first.
var options = new WebApplicationOptions
{
    Args = args,
    ContentRootPath = Directory.GetCurrentDirectory(),
};

var builder = WebApplication.CreateBuilder(options);

// Clear existing health check registrations to prevent duplicates
builder.Services.Configure<HealthCheckServiceOptions>(healthOptions =>
{
    healthOptions.Registrations.Clear();
});

// Add services
builder.Services.AddRouting();
builder.Services.AddControllers();

// Add Debug Dashboard for testing
builder.Services.AddDebugDashboard(dashboardOptions =>
{
    dashboardOptions.DatabasePath = $":memory:{Guid.NewGuid()}";
    dashboardOptions.IsEnabled = true;
    dashboardOptions.LogRequestBodies = true;
    dashboardOptions.LogResponseBodies = true;
    dashboardOptions.LogSqlQueries = true;
    dashboardOptions.LogExceptions = true;
    dashboardOptions.EnablePerformanceCounters = true;
    dashboardOptions.AllowDataExport = true;
    dashboardOptions.MaxEntries = 1000;
});

var app = builder.Build();

// Configure the HTTP request pipeline
app.UseRouting();
app.UseDebugDashboard();

app.MapGet("/test", async context =>
{
    await context.Response.WriteAsync("Test endpoint");
});

app.MapGet("/test-throw", async context =>
{
    await Task.CompletedTask;
    throw new InvalidOperationException("boom");
});

// Exercises outgoing HTTP capture: calls whatever url the test points it at with a plain
// `new HttpClient()`, optionally attaching a body/header that should get redacted.
app.MapGet("/test-outgoing", async context =>
{
    var url = context.Request.Query["url"].ToString();
    var withBody = context.Request.Query["withBody"] == "true";
    var withAuthHeader = context.Request.Query["withAuthHeader"] == "true";

    using var client = new HttpClient();
    if (int.TryParse(context.Request.Query["timeoutMs"], out var timeoutMs))
    {
        client.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
    }
    if (withAuthHeader)
    {
        client.DefaultRequestHeaders.Add("Authorization", "Bearer secret-token");
    }

    try
    {
        HttpResponseMessage response;
        if (withBody)
        {
            var content = new StringContent("{\"username\":\"bob\",\"password\":\"hunter2\"}", System.Text.Encoding.UTF8, "application/json");
            response = await client.PostAsync(url, content);
        }
        else
        {
            response = await client.GetAsync(url);
        }
        var body = await response.Content.ReadAsStringAsync();
        context.Response.StatusCode = (int)response.StatusCode;
        await context.Response.WriteAsync(body);
    }
    catch (Exception ex)
    {
        context.Response.StatusCode = 502;
        await context.Response.WriteAsync(ex.Message);
    }
});

// Timeline capture: each endpoint runs a fixed sequence of work against in-memory SQLite.
static (SqliteConnection, WidgetContext) NewDb(HttpContext ctx)
{
    var conn = new SqliteConnection("DataSource=:memory:");
    conn.Open();
    var opts = new DbContextOptionsBuilder<WidgetContext>()
        .UseSqlite(conn)
        .AddInterceptors(ctx.RequestServices.GetRequiredService<DebugCommandInterceptor>())
        .Options;
    return (conn, new WidgetContext(opts));
}

app.MapGet("/test-timeline", async context =>
{
    var (conn, db) = NewDb(context);
    using (conn)
    await using (db)
    {
        await db.Database.EnsureCreatedAsync();
        db.Widgets.Add(new Widget { Name = "a" });
        await db.SaveChangesAsync();
        await db.Widgets.ToListAsync();
    }

    using var client = new HttpClient();
    await client.GetAsync(context.Request.Query["url"].ToString());

    await context.RequestServices.GetRequiredService<IDebugLogger>().LogInfoAsync("timeline log");
    DebugDump.Dump(new { step = 4 }, "timeline dump");

    await context.Response.WriteAsync("ok");
});

app.MapGet("/test-timeline-sync", async context =>
{
    var (conn, db) = NewDb(context);
    using (conn)
    using (db)
    {
        db.Database.EnsureCreated();
        db.Widgets.Add(new Widget { Name = "a" });
        db.SaveChanges();
        db.Widgets.ToList();
        db.Widgets.ToList();
        db.Widgets.Count();
    }
    await context.Response.WriteAsync("ok");
});

app.MapGet("/test-timeline-slow", async context =>
{
    var (conn, db) = NewDb(context);
    using (conn)
    await using (db)
    {
        conn.CreateFunction("nap", (long ms) => { Thread.Sleep((int)ms); return 1L; });
        await db.Database.ExecuteSqlRawAsync("select 1");
        await db.Database.ExecuteSqlRawAsync("select nap(250)");
    }
    await context.Response.WriteAsync("ok");
});

app.MapGet("/test-timeline-fail", async context =>
{
    var (conn, db) = NewDb(context);
    using (conn)
    await using (db)
    {
        try { db.Database.ExecuteSqlRaw("select * from nope"); } catch { }
        try { await db.Database.ExecuteSqlRawAsync("select * from nope"); } catch { }
    }
    await context.Response.WriteAsync("ok");
});

app.MapGet("/test-timeline-parallel", async context =>
{
    var url = context.Request.Query["url"].ToString();
    using var client = new HttpClient();
    await Task.WhenAll(client.GetAsync(url), client.GetAsync(url));
    await context.Response.WriteAsync("ok");
});

// Dapper on a provider that reports nothing itself, through WithDebugDashboard().
app.MapGet("/test-dapper", async context =>
{
    using var raw = new SqliteConnection("DataSource=:memory:");
    using var conn = raw.WithDebugDashboard();
    await conn.OpenAsync();
    await conn.ExecuteAsync("create table widget (id integer primary key, name text)");
    await conn.ExecuteAsync("insert into widget (name) values (@name)", new { name = "a" });
    var names = await conn.QueryAsync<string>("select name from widget where name = @name", new { name = "a" });
    var count = conn.ExecuteScalar<long>("select count(*) from widget");
    using (var tx = conn.BeginTransaction())
    {
        conn.Execute("insert into widget (name) values (@name)", new { name = "b" }, tx);
        tx.Commit();
    }
    try { await conn.QueryAsync("select * from missing_table"); }
    catch (SqliteException) { }
    await context.Response.WriteAsync($"{names.Single()} {count} {conn.ExecuteScalar<long>("select count(*) from widget")}");
});

// Dapper and EF Core on a real SQL Server (CI only, see SqlServerFactAttribute).
app.MapGet("/test-sqlserver", async context =>
{
    var cs = Environment.GetEnvironmentVariable("SQLSERVER_CONNECTION")!;
    await using (var conn = new SqlConnection(cs))
    {
        await conn.QueryAsync<int>("select @id as id", new { id = 42 });
        conn.Execute("select 1");
    }

    var efCs = new SqlConnectionStringBuilder(cs) { InitialCatalog = $"dash_net{Environment.Version.Major}" }.ConnectionString;
    var opts = new DbContextOptionsBuilder<WidgetContext>()
        .UseSqlServer(efCs)
        .AddInterceptors(context.RequestServices.GetRequiredService<DebugCommandInterceptor>())
        .Options;
    await using (var db = new WidgetContext(opts))
    {
        await db.Database.EnsureCreatedAsync();
        await db.Widgets.Where(w => w.Name == "ef-probe").ToListAsync();
    }
    await context.Response.WriteAsync("ok");
});

// Dapper (plain and wrapped) and EF Core on a real Postgres (CI only, see PostgresFactAttribute).
app.MapGet("/test-postgres", async context =>
{
    var cs = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION")!;
    await using (var conn = new NpgsqlConnection(cs))
    {
        await conn.QueryAsync<int>("select @id as id", new { id = 42 });
    }
    using (var wrapped = new NpgsqlConnection(cs).WithDebugDashboard())
    {
        await wrapped.QueryAsync<int>("select @w as w", new { w = 7 });
    }

    // dotnet test runs net8/net10/net11 at once; each gets its own database for EF's tables
    var efCs = new NpgsqlConnectionStringBuilder(cs) { Database = $"dash_net{Environment.Version.Major}" }.ConnectionString;
    var opts = new DbContextOptionsBuilder<WidgetContext>()
        .UseNpgsql(efCs)
        .AddInterceptors(context.RequestServices.GetRequiredService<DebugCommandInterceptor>())
        .Options;
    await using (var db = new WidgetContext(opts))
    {
        await db.Database.EnsureCreatedAsync();
        await db.Widgets.Where(w => w.Name == "ef-probe").ToListAsync();
    }
    await context.Response.WriteAsync("ok");
});

app.MapControllers();

app.Run();

// This is needed for WebApplicationFactory
public partial class Program { }
