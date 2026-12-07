using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using AspNetDebugDashboard.Storage;
using AspNetDebugDashboard.Capture;
using AspNetDebugDashboard.Capture.Cache;
using AspNetDebugDashboard.Interceptors;
using AspNetDebugDashboard.Services;
using AspNetDebugDashboard.Suite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AspNetDebugDashboard.Extensions;

public static class ServiceCollectionExtensions
{
    private const string DashboardIcon = "<svg width=\"15\" height=\"15\" viewBox=\"0 0 16 16\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.5\"><rect x=\"2\" y=\"2\" width=\"5\" height=\"5\" rx=\"1\"/><rect x=\"9\" y=\"2\" width=\"5\" height=\"5\" rx=\"1\"/><rect x=\"2\" y=\"9\" width=\"5\" height=\"5\" rx=\"1\"/><rect x=\"9\" y=\"9\" width=\"5\" height=\"5\" rx=\"1\"/></svg>";

    public static IServiceCollection AddDebugDashboard(this IServiceCollection services, Action<DebugConfiguration>? configure = null)
    {
        var config = new DebugConfiguration();
        configure?.Invoke(config);
        
        services.Configure<DebugConfiguration>(options =>
        {
            options.IsEnabled = config.IsEnabled;
            options.DatabasePath = config.DatabasePath;
            options.BasePath = config.BasePath;
            options.MaxEntries = config.MaxEntries;
            options.LogRequestBodies = config.LogRequestBodies;
            options.LogResponseBodies = config.LogResponseBodies;
            options.LogSqlQueries = config.LogSqlQueries;
            options.LogExceptions = config.LogExceptions;
            options.ExcludedPaths = config.ExcludedPaths;
            options.ExcludedHeaders = config.ExcludedHeaders;
            options.RedactedBodyFields = config.RedactedBodyFields;
            options.AllowedEnvironments = config.AllowedEnvironments;
            options.AuthorizationFilter = config.AuthorizationFilter;
            options.MaxBodySize = config.MaxBodySize;
            options.RetentionPeriod = config.RetentionPeriod;
            options.EnablePerformanceCounters = config.EnablePerformanceCounters;
            options.EnableDetailedSqlLogging = config.EnableDetailedSqlLogging;
            options.AllowDataExport = config.AllowDataExport;
            options.AllowDataImport = config.AllowDataImport;
            options.SlowQueryThresholdMs = config.SlowQueryThresholdMs;
            options.SlowRequestThresholdMs = config.SlowRequestThresholdMs;
            options.TimeZone = config.TimeZone;
            options.EnableStackTraceCapture = config.EnableStackTraceCapture;
            options.MaxStackTraceDepth = config.MaxStackTraceDepth;
            options.EnableMemoryProfiling = config.EnableMemoryProfiling;
            options.EnableCpuProfiling = config.EnableCpuProfiling;
            options.CleanupInterval = config.CleanupInterval;
            options.MaxDatabaseSize = config.MaxDatabaseSize;
            options.EmitActivities = config.EmitActivities;
            options.EnableRealTimeUpdates = config.EnableRealTimeUpdates;
            options.CaptureOutgoingHttp = config.CaptureOutgoingHttp;
            options.CaptureOutgoingHttpBodies = config.CaptureOutgoingHttpBodies;
            options.MaxOutgoingBodySize = config.MaxOutgoingBodySize;
            options.CaptureUnattachedOutgoingHttp = config.CaptureUnattachedOutgoingHttp;
            options.CaptureAdoNet = config.CaptureAdoNet;
            options.CaptureCache = config.CaptureCache;
            options.MaxCacheEntriesPerRequest = config.MaxCacheEntriesPerRequest;
            options.DumpMaxDepth = config.DumpMaxDepth;
            options.DumpMaxItems = config.DumpMaxItems;
            options.DumpMaxSize = config.DumpMaxSize;
            options.MaxDumpsPerRequest = config.MaxDumpsPerRequest;
        });
        
        // Advertise the dashboard to the shared suite sidebar (first slot)
        services.AddSuitePanel(new Suite.SuitePanel("Dashboard", config.BasePath, DashboardIcon, 0));

        // Register core services
        services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddSingleton<DebugContext>();
        services.AddSingleton<DebugEventBus>();
        services.AddScoped<IDebugLogger, Core.Services.DebugLogger>();
        services.AddScoped<IDebugDashboardService, DebugDashboardService>();
        
        // Register storage
        services.AddLiteDbStorage(config);
        
        // Register EF Core interceptor
        services.AddSingleton<DebugCommandInterceptor>();

        // Register background services
        if (config.IsEnabled && config.CleanupInterval.HasValue)
        {
            services.AddHostedService<DebugDashboardCleanupService>();
        }

        if (config.IsEnabled && config.CaptureOutgoingHttp)
        {
            services.AddHostedService<OutgoingHttpObserver>();
        }

        if (config.IsEnabled && config.LogSqlQueries && config.CaptureAdoNet)
        {
            services.AddHostedService<SqlClientObserver>();
            services.AddHostedService<DbActivityObserver>();
        }

        services.TryAddSingleton(sp => new CacheRecorder(sp));
        if (config.IsEnabled && config.CaptureCache)
        {
            services.AddHostedService<FusionCacheObserver>();
        }

        // Register health checks
        services.AddHealthChecks()
            .AddCheck<DebugDashboardHealthCheck>("debug-dashboard", 
                failureStatus: HealthStatus.Degraded,
                tags: new[] { "debug", "dashboard" });
        
        // Add MVC services for the dashboard
        services.AddControllersWithViews()
            .AddApplicationPart(typeof(ServiceCollectionExtensions).Assembly);
        
        return services;
    }
    
    public static IServiceCollection AddDebugDashboardEntityFramework(this IServiceCollection services)
    {
        services.AddScoped<DebugCommandInterceptor>();
        return services;
    }
    
    [Obsolete("Has no effect. The dashboard polls the API and no longer uses SignalR.")]
    public static IServiceCollection AddDebugDashboardSignalR(this IServiceCollection services) => services;

    public static IServiceCollection AddDebugDashboardCleanup(this IServiceCollection services, TimeSpan? interval = null)
    {
        services.Configure<DebugConfiguration>(options =>
        {
            options.CleanupInterval = interval ?? TimeSpan.FromHours(1);
        });

        services.AddHostedService<DebugDashboardCleanupService>();
        return services;
    }
}
