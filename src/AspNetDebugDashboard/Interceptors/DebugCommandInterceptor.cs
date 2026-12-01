using AspNetDebugDashboard.Capture;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http;

namespace AspNetDebugDashboard.Interceptors;

// Records executed commands from EF's Executed/Failed callbacks. The command
// itself is never touched: mutating CommandText mid-pipeline breaks providers
// (SQLite throws if a reader is open) and changes what the database sees.
public class DebugCommandInterceptor : DbCommandInterceptor
{
    private readonly IServiceProvider _serviceProvider;

    public DebugCommandInterceptor(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        Log(command, eventData.Duration, true, null, null);
        return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override DbDataReader ReaderExecuted(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        Log(command, eventData.Duration, true, null, null);
        return base.ReaderExecuted(command, eventData, result);
    }

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        Log(command, eventData.Duration, true, null, result);
        return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override int NonQueryExecuted(
        DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Log(command, eventData.Duration, true, null, result);
        return base.NonQueryExecuted(command, eventData, result);
    }

    public override async ValueTask<object?> ScalarExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, object? result,
        CancellationToken cancellationToken = default)
    {
        Log(command, eventData.Duration, true, null, null);
        return await base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override object? ScalarExecuted(
        DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Log(command, eventData.Duration, true, null, null);
        return base.ScalarExecuted(command, eventData, result);
    }

    public override async Task CommandFailedAsync(
        DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Log(command, eventData.Duration, false, eventData.Exception?.Message, null);
        await base.CommandFailedAsync(command, eventData, cancellationToken);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        Log(command, eventData.Duration, false, eventData.Exception?.Message, null);
        base.CommandFailed(command, eventData);
    }

    // Claimed before the provider runs it, so the SqlClient listener (which sees EF's
    // commands too) doesn't record them a second time.
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Begin(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Begin(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Begin(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Begin(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Begin(command);
        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Begin(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    // Counted as in flight for the Npgsql/MySqlConnector activity observer until Executed,
    // Failed or Canceled
    private static void Begin(DbCommand command)
    {
        SqlCapture.Claim(command);
        SqlCapture.Enter(DebugContext.Current.Value);
    }

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData)
    {
        SqlCapture.Leave(DebugContext.Current.Value);
        base.CommandCanceled(command, eventData);
    }

    public override Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        SqlCapture.Leave(DebugContext.Current.Value);
        return base.CommandCanceledAsync(command, eventData, cancellationToken);
    }

    private void Log(DbCommand command, TimeSpan duration, bool success, string? error, int? rowsAffected)
    {
        SqlCapture.Leave(DebugContext.Current.Value);

        var config = _serviceProvider.GetService<IOptions<DebugConfiguration>>()?.Value;
        if (config is not { LogSqlQueries: true }) return;

        var env = _serviceProvider.GetService<IWebHostEnvironment>();
        if (env == null || !DebugDashboardAccess.IsActive(config, env)) return;

        // The scope behind _serviceProvider can be gone by the time the background work
        // runs (last query of a request, host shutdown), so resolve everything up front.
        var storage = _serviceProvider.GetService<IDebugStorage>();
        if (storage == null) return;
        var context = _serviceProvider.GetService<DebugContext>();
        var logger = _serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<DebugCommandInterceptor>();

        var requestId = _serviceProvider.GetService<IHttpContextAccessor>()?.HttpContext?.TraceIdentifier;

        // EF reports the callback after the command ran, so the start is now minus its duration
        var offset = context?.OffsetMs(DebugContext.Current.Value) - duration.TotalMilliseconds;

        // Snapshot everything from the DbCommand now, it may be disposed or reused by the
        // time the background store runs.
        var entry = SqlCapture.Entry(config, requestId, command.CommandText, SqlCapture.Parameters(command),
            duration, offset, success, error, rowsAffected, command.Connection?.Database);

        SqlCapture.Record(entry, context, storage, logger, config.EmitActivities);
    }
}
