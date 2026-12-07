using AspNetDebugDashboard.Extensions;
using AspNetMailbox;
using AspNetFlags;
using AspNetJobs;
using AspNetVitals;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using SampleApp.Data;
using SampleApp.Services;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        // Handle circular references in JSON serialization
        options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
        options.JsonSerializerOptions.WriteIndented = true;
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Add Debug Dashboard first
builder.Services.AddDebugDashboard(config =>
{
    config.IsEnabled = true;
    config.LogRequestBodies = true;
    config.LogResponseBodies = true;
    config.LogSqlQueries = true;
    config.LogExceptions = true;
    config.MaxEntries = 1000;
    config.CaptureOutgoingHttpBodies = true;
    config.ExcludedPaths.Add("/internal/"); // the slow stand-in behind GET /api/orders/report
});

// SQLite so the EF interceptor has real SQL to capture
builder.Services.AddDbContext<SampleDbContext>((sp, options) =>
{
    options.UseSqlite("Data Source=sample.db");
    options.AddInterceptors(new LatencyInterceptor());
    options.AddDebugDashboard(sp);
});

// Mailbox: capture outbound email at /_mailbox (SMTP sink on :2525).
// AlwaysRunSink so the demo works even though the sample runs as Production.
builder.Services.AddMailbox(o => o.AlwaysRunSink = true);

// Feature flags at /_flags
builder.Services.AddFlags();

// Background jobs at /_jobs
builder.Services.AddJobs();

// Vitals at /_vitals (picks up the health checks below automatically)
builder.Services.AddVitals();
builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy("running"))
    .AddCheck("database", () => HealthCheckResult.Healthy("sqlite reachable"))
    .AddCheck("disk-space", () => HealthCheckResult.Degraded("82% used"))
    .AddCheck("redis-cache", () => HealthCheckResult.Unhealthy("connection refused"));

// Add sample services
builder.Services.AddScoped<IProductService, ProductService>();
builder.Services.AddScoped<IOrderService, OrderService>();

// Plain HttpClient so calls made from ExternalApiController show up under Outgoing/HTTP
builder.Services.AddHttpClient();

// Cache capture: after the app's own cache registrations
builder.Services.AddMemoryCache();
builder.Services.AddHybridCache();
builder.Services.AddDebugDashboardCache();

var app = builder.Build();

// IMPORTANT: Force enable Debug Dashboard regardless of environment
app.UseDebugDashboard(forceEnable: true);
app.UseMailbox(forceEnable: true);
app.UseFlags(forceEnable: true);
app.UseJobs(forceEnable: true);
app.UseVitals(forceEnable: true);

// Enqueue a few demo jobs so /_jobs has something to show.
{
    var jobs = app.Services.GetRequiredService<IJobQueue>();
    jobs.Enqueue("send-welcome-email", async ct => await Task.Delay(120, ct));
    jobs.Enqueue("rebuild-search-index", async ct => await Task.Delay(900, ct));
    jobs.Enqueue("generate-invoice-pdf", async ct => await Task.Delay(300, ct));
    jobs.Enqueue("sync-inventory", _ => throw new InvalidOperationException("upstream returned 503"));
    jobs.Enqueue("nightly-report", async ct => await Task.Delay(2500, ct));
}

// Seed a few flags so the demo has something to toggle (auto-discovered on first check).
using (var scope = app.Services.CreateScope())
{
    var ff = scope.ServiceProvider.GetRequiredService<IFeatureFlags>();
    foreach (var n in new[] { "new-checkout", "dark-mode", "beta-search", "promo-banner" }) ff.IsEnabled(n);
    ff.Set("dark-mode", true);
    ff.Set("beta-search", true);
}

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseAuthorization();

// Add routing and map controllers (including debug dashboard controllers)
app.UseRouting();
app.MapControllers();

// Seed database
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
    await SeedData.SeedAsync(context);
}

app.Run();

// Make the implicit Program class accessible to other assemblies
public partial class Program { }
