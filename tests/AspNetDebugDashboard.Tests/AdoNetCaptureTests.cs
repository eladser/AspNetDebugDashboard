using System.Data.Common;
using System.Diagnostics;
using AspNetDebugDashboard.Capture;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
using AspNetDebugDashboard.Extensions;
using AspNetDebugDashboard.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AspNetDebugDashboard.Tests;

public class SqlClientObserverTests : IAsyncLifetime
{
    private readonly DebugContext _context = new();
    private readonly List<SqlQueryEntry> _stored = new();
    private readonly DebugConfiguration _config = new();
    private SqlClientObserver _observer = null!;
    private DiagnosticListener _listener = null!;
    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    public async Task InitializeAsync()
    {
        var storage = new Mock<IDebugStorage>();
        storage.Setup(s => s.StoreSqlQueryAsync(It.IsAny<SqlQueryEntry>()))
            .Callback<SqlQueryEntry>(e => { lock (_stored) _stored.Add(e); })
            .ReturnsAsync("id");
        var services = new ServiceCollection().AddSingleton(storage.Object).BuildServiceProvider();
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns("Development");

        _observer = new SqlClientObserver(services, _context, Options.Create(_config), env.Object);
        await _observer.StartAsync(default);
        _listener = new DiagnosticListener(SqlClientObserver.ListenerName);
    }

    public async Task DisposeAsync()
    {
        DebugContext.Current.Value = null;
        await _observer.StopAsync(default);
        _listener.Dispose();
        _conn.Dispose();
    }

    private DbCommand Command(string text = "select @id")
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = text;
        cmd.Parameters.AddWithValue("@id", 7);
        return cmd;
    }

    private RequestEntry InRequest()
    {
        var id = Guid.NewGuid().ToString();
        var req = new RequestEntry { RequestId = id };
        _context.StartRequest(id, req);
        DebugContext.Current.Value = new RequestScope(id, null) { StartTimestamp = Stopwatch.GetTimestamp() };
        return req;
    }

    // queries are held aside while the request runs and merged into it when it completes
    private List<SqlQueryEntry> Queries(RequestEntry req) => _context.CompleteRequest(req.RequestId)!.SqlQueries;

    private async Task<SqlQueryEntry> StoredAsync()
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000)
        {
            lock (_stored) if (_stored.Count > 0) return _stored[0];
            await Task.Delay(10);
        }
        throw new Xunit.Sdk.XunitException("nothing stored");
    }

    [Fact]
    public async Task Command_is_recorded_on_its_request_with_text_parameters_and_offset()
    {
        var req = InRequest();
        var cmd = Command();

        // SqlClient before 6.0 sends anonymous objects
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Operation = "ExecuteReader", Command = cmd, Timestamp = 1L });
        cmd.CommandText = "changed after it ran";
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { OperationId = Guid.NewGuid(), Command = cmd, Timestamp = 2L });

        var q = Queries(req).Should().ContainSingle().Subject;
        q.Query.Should().Be("select @id");
        q.Parameters.Should().ContainKey("@id").WhoseValue.Should().Be(7);
        q.IsSuccessful.Should().BeTrue();
        q.StartOffsetMs.Should().NotBeNull();
        q.DurationMs.Should().NotBeNull();
        q.RequestId.Should().Be(req.RequestId);
        (await StoredAsync()).Query.Should().Be("select @id");
    }

    [Fact]
    public void Typed_payloads_are_read_as_key_value_lists()
    {
        // SqlClient 6+ payload types implement IReadOnlyList<KeyValuePair<string, object>>
        var req = InRequest();
        var cmd = Command();
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new List<KeyValuePair<string, object>> { new("Command", cmd), new("Timestamp", 1L) });
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new List<KeyValuePair<string, object>> { new("Command", cmd) });

        Queries(req).Should().ContainSingle().Which.Query.Should().Be("select @id");
    }

    [Fact]
    public void Error_event_records_a_failed_query()
    {
        var req = InRequest();
        var cmd = Command("select * from nowhere");
        _listener.Write("System.Data.SqlClient.WriteCommandBefore", new { Command = cmd });
        _listener.Write("System.Data.SqlClient.WriteCommandError", new { Command = cmd, Exception = new InvalidOperationException("Invalid object name 'nowhere'.") });

        var q = Queries(req).Should().ContainSingle().Subject;
        q.IsSuccessful.Should().BeFalse();
        q.Error.Should().Be("Invalid object name 'nowhere'.");
    }

    [Fact]
    public void Commands_already_claimed_by_ef_are_skipped()
    {
        var req = InRequest();
        var cmd = Command();
        SqlCapture.Claim(cmd);
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = cmd });
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { Command = cmd });

        Queries(req).Should().BeEmpty();
    }

    [Fact]
    public async Task Outside_a_request_the_query_is_stored_but_not_attached()
    {
        DebugContext.Current.Value = null;
        var cmd = Command();
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = cmd });
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { Command = cmd });

        var q = await StoredAsync();
        q.RequestId.Should().BeEmpty();
        q.StartOffsetMs.Should().BeNull();
    }

    [Fact]
    public void After_without_before_is_ignored()
    {
        var req = InRequest();
        _listener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { Command = Command() });
        Queries(req).Should().BeEmpty();
    }

    [Fact]
    public async Task Turned_off_it_doesnt_subscribe()
    {
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns("Development");
        var off = new SqlClientObserver(new ServiceCollection().BuildServiceProvider(), _context,
            Options.Create(new DebugConfiguration { CaptureAdoNet = false }), env.Object);
        await off.StartAsync(default);
        await _observer.StopAsync(default);

        var req = InRequest();
        var cmd = Command();
        using var listener = new DiagnosticListener(SqlClientObserver.ListenerName);
        listener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = cmd });
        listener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { Command = cmd });
        Queries(req).Should().BeEmpty();
    }

    [Fact]
    public void Ef_interceptor_claims_its_commands_before_they_run()
    {
        SqlCapture.Active = true;
        var claimed = new List<bool>();
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var opts = new DbContextOptionsBuilder<WidgetContext>()
            .UseSqlite(conn)
            .AddInterceptors(new DebugCommandInterceptor(new ServiceCollection().BuildServiceProvider()), new ClaimProbe(claimed))
            .Options;
        using var db = new WidgetContext(opts);
        db.Database.EnsureCreated();
        db.Widgets.Add(new Widget { Name = "a" });
        db.SaveChanges();
        db.Widgets.Count().Should().Be(1);

        claimed.Should().NotBeEmpty().And.OnlyContain(c => c);
    }

    [Fact]
    public void Nothing_is_claimed_until_capture_is_active()
    {
        // in production the interceptor's claim must not touch the shared table
        SqlCapture.Active = false;
        try
        {
            var cmd = Command();
            SqlCapture.Claim(cmd);
            SqlCapture.IsClaimed(cmd).Should().BeFalse();
        }
        finally { SqlCapture.Active = true; }
    }

    [Fact]
    public async Task A_second_host_leaves_the_first_hosts_request_alone()
    {
        var otherStorage = new Mock<IDebugStorage>();
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns("Development");
        var otherContext = new DebugContext();
        var other = new SqlClientObserver(new ServiceCollection().AddSingleton(otherStorage.Object).BuildServiceProvider(),
            otherContext, Options.Create(new DebugConfiguration()), env.Object);
        await other.StartAsync(default);
        try
        {
            var req = InRequest(); // on this test's context, not the other host's
            var cmd = Command();
            _listener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = cmd });
            _listener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { Command = cmd });

            Queries(req).Should().ContainSingle();
            await StoredAsync();
            await Task.Delay(100);
            otherStorage.Verify(s => s.StoreSqlQueryAsync(It.IsAny<SqlQueryEntry>()), Times.Never);
        }
        finally { await other.StopAsync(default); }
    }

    // runs after the dashboard's interceptor, so it sees what the SqlClient listener would
    private sealed class ClaimProbe(List<bool> seen) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            seen.Add(SqlCapture.IsClaimed(command));
            return result;
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            seen.Add(SqlCapture.IsClaimed(command));
            return result;
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            seen.Add(SqlCapture.IsClaimed(command));
            return result;
        }
    }
}

public class WithDebugDashboardTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;

    public Task InitializeAsync()
    {
        DebugContext.Current.Value = null;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseContentRoot(Directory.GetCurrentDirectory());
        });
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        SqlCapture.Detach();
        DebugDump.Detach();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private IDebugStorage Storage => _factory.Services.GetRequiredService<IDebugStorage>();

    private async Task<RequestEntry> RunAsync(string path)
    {
        var body = await _factory.CreateClient().GetStringAsync(path);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000)
        {
            var list = await Storage.GetRequestsAsync(new DebugFilter { PageSize = 50 });
            var hit = list.Items.FirstOrDefault(r => r.Path == path);
            if (hit != null) return (await Storage.GetRequestAsync(hit.Id))!;
            await Task.Delay(25);
        }
        throw new Xunit.Sdk.XunitException($"{path} not stored, body: {body}");
    }

    [Fact]
    public async Task Dapper_on_a_wrapped_connection_is_captured_with_parameters_and_rows()
    {
        var req = await RunAsync("/test-dapper");
        var qs = req.SqlQueries;

        var insert = qs.First(q => q.Query.StartsWith("insert"));
        insert.Parameters.Should().ContainKey("name").WhoseValue.Should().Be("a");
        insert.RowsAffected.Should().Be(1);

        var select = qs.Single(q => q.Query.StartsWith("select name"));
        select.Parameters["name"].Should().Be("a");
        select.IsSuccessful.Should().BeTrue();

        qs.Should().Contain(q => q.Query == "select count(*) from widget");
        qs.Count(q => q.Query.StartsWith("insert")).Should().Be(2, "the one in the transaction counts too");

        var failed = qs.Single(q => q.Query == "select * from missing_table");
        failed.IsSuccessful.Should().BeFalse();
        failed.Error.Should().Contain("missing_table");

        qs.Should().OnlyContain(q => q.StartOffsetMs != null && q.DurationMs != null);
        qs.Select(q => q.StartOffsetMs).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task The_app_sees_the_same_results_through_the_wrapper()
    {
        (await _factory.CreateClient().GetStringAsync("/test-dapper")).Should().Be("a 1 2");
    }

    [Fact]
    public async Task A_command_ef_already_claimed_is_not_recorded_again_by_the_wrapper()
    {
        // EF on a wrapped connection: the interceptor claims the wrapper's command first
        var storage = new Mock<IDebugStorage>();
        SqlCapture.Attach(storage.Object, new DebugContext(), new DebugConfiguration(), null);
        using var conn = new SqliteConnection("DataSource=:memory:").WithDebugDashboard();
        conn.Open();

        using (var mine = conn.CreateCommand())
        {
            mine.CommandText = "select 1";
            mine.ExecuteScalar();
        }
        using (var efs = conn.CreateCommand())
        {
            efs.CommandText = "select 2";
            SqlCapture.Claim(efs);
            efs.ExecuteScalar();
        }

        await Task.Delay(200);
        storage.Verify(s => s.StoreSqlQueryAsync(It.Is<SqlQueryEntry>(q => q.Query == "select 1")), Times.Once);
        storage.Verify(s => s.StoreSqlQueryAsync(It.Is<SqlQueryEntry>(q => q.Query == "select 2")), Times.Never);
    }

    [Fact]
    public void Without_an_active_dashboard_the_connection_comes_back_as_is()
    {
        SqlCapture.Detach();
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.WithDebugDashboard().Should().BeSameAs(conn);
    }
}

public class DashboardUrlTests
{
    [Theory]
    [InlineData("http://[::]:5000", "/_debug", "http://localhost:5000/_debug")]
    [InlineData("http://+:80", "/_debug", "http://localhost:80/_debug")]
    [InlineData("http://*:8080/", "/_debug", "http://localhost:8080/_debug")]
    [InlineData("http://0.0.0.0:5000", "/dev/debug/", "http://localhost:5000/dev/debug")]
    [InlineData("https://localhost:7001/", "/_debug", "https://localhost:7001/_debug")]
    [InlineData("http://127.0.0.1:5000", "_debug", "http://127.0.0.1:5000/_debug")]
    public void Wildcard_binds_become_localhost(string address, string basePath, string url)
    {
        Extensions.ApplicationBuilderExtensions.DashboardUrl(address, basePath).Should().Be(url);
    }
}

// Needs a real SQL Server: CI starts one and sets SQLSERVER_CONNECTION.
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SQLSERVER_CONNECTION")))
            Skip = "SQLSERVER_CONNECTION not set";
    }
}

public class SqlServerCaptureTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;

    public Task InitializeAsync()
    {
        DebugContext.Current.Value = null;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseContentRoot(Directory.GetCurrentDirectory());
        });
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        SqlCapture.Detach();
        DebugDump.Detach();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [SqlServerFact]
    public async Task Dapper_on_SqlClient_is_captured_and_ef_queries_only_once()
    {
        (await _factory.CreateClient().GetStringAsync("/test-sqlserver")).Should().Be("ok");

        var storage = _factory.Services.GetRequiredService<IDebugStorage>();
        RequestEntry? req = null;
        var sw = Stopwatch.StartNew();
        while (req == null && sw.ElapsedMilliseconds < 10000)
        {
            var hit = (await storage.GetRequestsAsync(new DebugFilter { PageSize = 50 })).Items.FirstOrDefault(r => r.Path == "/test-sqlserver");
            if (hit != null) req = await storage.GetRequestAsync(hit.Id);
            else await Task.Delay(50);
        }
        req.Should().NotBeNull();
        var qs = req!.SqlQueries;

        var dapper = qs.Should().ContainSingle(q => q.Query == "select @id as id").Subject;
        dapper.Parameters.Should().ContainKey("id").WhoseValue.Should().Be(42); // Dapper names them without the @
        dapper.StartOffsetMs.Should().NotBeNull();

        qs.Should().ContainSingle(q => q.Query == "select 1");
        qs.Should().ContainSingle(q => q.Query.Contains("ef-probe"), "EF's query comes from the interceptor, not again from the listener");
    }
}
