using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using AspNetDebugDashboard.Core.Services;

namespace AspNetDebugDashboard.Capture;

// A pass-through connection whose commands record themselves. Only the command calls are
// timed (up to the reader coming back, same as the EF and SqlClient capture); everything
// else goes straight to the real connection. Transactions and readers are the provider's
// own objects, so code that hands them back to the provider keeps working.
internal sealed class DebugDbConnection : DbConnection
{
    internal DbConnection Inner { get; }

    public DebugDbConnection(DbConnection inner)
    {
        Inner = inner;
        Inner.StateChange += (_, e) => OnStateChange(e);
    }

    [AllowNull]
    public override string ConnectionString
    {
        get => Inner.ConnectionString;
        set => Inner.ConnectionString = value;
    }

    public override string Database => Inner.Database;
    public override string DataSource => Inner.DataSource;
    public override string ServerVersion => Inner.ServerVersion;
    public override ConnectionState State => Inner.State;
    public override int ConnectionTimeout => Inner.ConnectionTimeout;

    public override void ChangeDatabase(string databaseName) => Inner.ChangeDatabase(databaseName);
    public override void Close() => Inner.Close();
    public override void Open() => Inner.Open();
    public override Task OpenAsync(CancellationToken cancellationToken) => Inner.OpenAsync(cancellationToken);
    public override void EnlistTransaction(System.Transactions.Transaction? transaction) => Inner.EnlistTransaction(transaction);
    public override DataTable GetSchema() => Inner.GetSchema();
    public override DataTable GetSchema(string collectionName) => Inner.GetSchema(collectionName);
    public override DataTable GetSchema(string collectionName, string?[] restrictionValues) => Inner.GetSchema(collectionName, restrictionValues);

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => Inner.BeginTransaction(isolationLevel);

    protected override ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
        => Inner.BeginTransactionAsync(isolationLevel, cancellationToken);

    public override Task CloseAsync() => Inner.CloseAsync();
    public override Task ChangeDatabaseAsync(string databaseName, CancellationToken cancellationToken = default)
        => Inner.ChangeDatabaseAsync(databaseName, cancellationToken);

    protected override DbProviderFactory? DbProviderFactory => DbProviderFactories.GetFactory(Inner);

    protected override DbCommand CreateDbCommand() => new DebugDbCommand(Inner.CreateCommand(), this);

    protected override void Dispose(bool disposing)
    {
        if (disposing) Inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await Inner.DisposeAsync().ConfigureAwait(false);
        Dispose(); // the inner one is already gone; this runs the base cleanup
    }
}

internal sealed class DebugDbCommand : DbCommand
{
    private readonly DbCommand _inner;
    private DbConnection? _connection;

    public DebugDbCommand(DbCommand inner, DebugDbConnection connection)
    {
        _inner = inner;
        _connection = connection;
        // this one is recorded here; keep the SqlClient listener off it
        SqlCapture.Claim(inner);
    }

    [AllowNull]
    public override string CommandText
    {
        get => _inner.CommandText;
        set => _inner.CommandText = value;
    }

    public override int CommandTimeout
    {
        get => _inner.CommandTimeout;
        set => _inner.CommandTimeout = value;
    }

    public override CommandType CommandType
    {
        get => _inner.CommandType;
        set => _inner.CommandType = value;
    }

    public override UpdateRowSource UpdatedRowSource
    {
        get => _inner.UpdatedRowSource;
        set => _inner.UpdatedRowSource = value;
    }

    public override bool DesignTimeVisible
    {
        get => _inner.DesignTimeVisible;
        set => _inner.DesignTimeVisible = value;
    }

    protected override DbConnection? DbConnection
    {
        get => _connection;
        set
        {
            _connection = value;
            _inner.Connection = value is DebugDbConnection d ? d.Inner : value;
        }
    }

    protected override DbTransaction? DbTransaction
    {
        get => _inner.Transaction;
        set => _inner.Transaction = value;
    }

    protected override DbParameterCollection DbParameterCollection => _inner.Parameters;

    public override void Cancel() => _inner.Cancel();
    public override void Prepare() => _inner.Prepare();
    protected override DbParameter CreateDbParameter() => _inner.CreateParameter();

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        var run = Start();
        try
        {
            var reader = _inner.ExecuteReader(behavior);
            Done(run, null, reader.RecordsAffected);
            return reader;
        }
        catch (Exception ex)
        {
            Done(run, ex, null);
            throw;
        }
    }

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        var run = Start();
        try
        {
            var reader = await _inner.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false);
            Done(run, null, reader.RecordsAffected);
            return reader;
        }
        catch (Exception ex)
        {
            Done(run, ex, null);
            throw;
        }
    }

    public override int ExecuteNonQuery()
    {
        var run = Start();
        try
        {
            var rows = _inner.ExecuteNonQuery();
            Done(run, null, rows);
            return rows;
        }
        catch (Exception ex)
        {
            Done(run, ex, null);
            throw;
        }
    }

    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        var run = Start();
        try
        {
            var rows = await _inner.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            Done(run, null, rows);
            return rows;
        }
        catch (Exception ex)
        {
            Done(run, ex, null);
            throw;
        }
    }

    public override object? ExecuteScalar()
    {
        var run = Start();
        try
        {
            var value = _inner.ExecuteScalar();
            Done(run, null, null);
            return value;
        }
        catch (Exception ex)
        {
            Done(run, ex, null);
            throw;
        }
    }

    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        var run = Start();
        try
        {
            var value = await _inner.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            Done(run, null, null);
            return value;
        }
        catch (Exception ex)
        {
            Done(run, ex, null);
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    // Taken before the command runs, on the caller's flow, so the request scope and the
    // text and parameters as sent are what gets recorded.
    private Run? Start()
    {
        var sink = SqlCapture.Current;
        // EF over a wrapped connection: the interceptor claimed this command and records it
        if (sink is null || !sink.Config.LogSqlQueries || SqlCapture.IsClaimed(this)) return null;

        try
        {
            var scope = DebugContext.Current.Value;
            var run = new Run(sink, Stopwatch.GetTimestamp(), scope?.RequestId, sink.Context.OffsetMs(scope),
                _inner.CommandText, SqlCapture.Parameters(_inner), _inner.Connection?.Database, scope);
            // recorded here, so the Npgsql/MySqlConnector activity observer leaves it alone
            SqlCapture.Enter(scope);
            return run;
        }
        catch
        {
            // a provider that throws reading its own parameters shouldn't fail the command
            return null;
        }
    }

    private static void Done(Run? run, Exception? error, int? rows)
    {
        if (run is null) return;
        SqlCapture.Leave(run.Scope);
        try
        {
            // RecordsAffected is -1 for a plain SELECT
            var entry = SqlCapture.Entry(run.Sink.Config, run.RequestId, run.Text, run.Parameters,
                Stopwatch.GetElapsedTime(run.Started), run.Offset, error is null, error?.Message,
                rows is >= 0 ? rows : null, run.Database);
            SqlCapture.Record(entry, run.Sink.Context, run.Sink.Storage, run.Sink.Logger, run.Sink.Config.EmitActivities);
        }
        catch
        {
            // recording a query must never change what the app's command does
        }
    }

    private sealed record Run(SqlCapture.Sink Sink, long Started, string? RequestId, double? Offset,
        string Text, Dictionary<string, object> Parameters, string? Database, RequestScope? Scope);
}
