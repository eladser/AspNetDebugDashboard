using System.Data.Common;
using System.Diagnostics;
using AspNetDebugDashboard.Capture;
using AspNetDebugDashboard.Core.Models;
using AspNetDebugDashboard.Core.Services;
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

public class DbActivityObserverTests : IAsyncLifetime
{
    private readonly DebugContext _context = new();
    private readonly DebugConfiguration _config = new();
    private readonly Mock<IDebugStorage> _storage = new();
    private readonly ActivitySource _npgsql = new("Npgsql");
    private readonly ActivitySource _mysql = new("MySqlConnector");
    private DbActivityObserver _observer = null!;

    public async Task InitializeAsync()
    {
        _storage.Setup(s => s.StoreSqlQueryAsync(It.IsAny<SqlQueryEntry>())).ReturnsAsync("id");
        _observer = Observer(_context, _config);
        await _observer.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        DebugContext.Current.Value = null;
        await _observer.StopAsync(default);
        _npgsql.Dispose();
        _mysql.Dispose();
    }

    private DbActivityObserver Observer(DebugContext context, DebugConfiguration config)
    {
        var services = new ServiceCollection().AddSingleton(_storage.Object).BuildServiceProvider();
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns("Development");
        return new DbActivityObserver(services, context, Options.Create(config), env.Object);
    }

    private (RequestEntry, RequestScope) InRequest()
    {
        var id = Guid.NewGuid().ToString();
        var req = new RequestEntry { RequestId = id };
        _context.StartRequest(id, req);
        var scope = new RequestScope(id, null) { StartTimestamp = Stopwatch.GetTimestamp() };
        DebugContext.Current.Value = scope;
        return (req, scope);
    }

    private List<SqlQueryEntry> Queries(RequestEntry req) => _context.CompleteRequest(req.RequestId)!.SqlQueries;

    // the provider sets the tags after the span has started
    private static void Run(ActivitySource src, string tag, string text, Action<Activity>? more = null)
    {
        using var a = src.StartActivity("Execute", ActivityKind.Client); // null with nobody listening
        if (a is null) return;
        a.SetTag(tag, text);
        more?.Invoke(a);
    }

    [Theory]
    [InlineData("Npgsql", "db.statement")]
    [InlineData("Npgsql", "db.query.text")]
    [InlineData("MySqlConnector", "db.statement")]
    [InlineData("MySqlConnector", "db.query.text")]
    public void Command_is_recorded_from_either_tag_with_no_parameters(string source, string tag)
    {
        var (req, _) = InRequest();
        Run(source == "Npgsql" ? _npgsql : _mysql, tag, "select 1");

        var q = Queries(req).Should().ContainSingle().Subject;
        q.Query.Should().Be("select 1");
        q.Parameters.Should().BeEmpty();
        q.IsSuccessful.Should().BeTrue();
        q.StartOffsetMs.Should().NotBeNull();
        q.DurationMs.Should().NotBeNull();
        q.RequestId.Should().Be(req.RequestId);
    }

    [Fact]
    public void Error_status_records_a_failed_query_with_the_description()
    {
        var (req, _) = InRequest();
        Run(_npgsql, "db.query.text", "select * from nowhere",
            a => a.SetStatus(ActivityStatusCode.Error, "relation nowhere does not exist"));

        var q = Queries(req).Should().ContainSingle().Subject;
        q.IsSuccessful.Should().BeFalse();
        q.Error.Should().Be("relation nowhere does not exist");
    }

    [Fact]
    public void Error_type_tag_is_used_when_the_status_has_no_description()
    {
        var (req, _) = InRequest();
        Run(_mysql, "db.query.text", "select * from nowhere", a =>
        {
            a.SetStatus(ActivityStatusCode.Error);
            a.SetTag("error.type", "MySqlException");
        });

        Queries(req).Should().ContainSingle().Which.Error.Should().Be("MySqlException");
    }

    [Fact]
    public void Spans_without_command_text_are_ignored()
    {
        var (req, _) = InRequest();
        using (_npgsql.StartActivity("Open")) { }
        Queries(req).Should().BeEmpty();
    }

    [Fact]
    public async Task Outside_a_request_nothing_is_recorded()
    {
        DebugContext.Current.Value = null;
        Run(_npgsql, "db.query.text", "select 1");

        await Task.Delay(100);
        _storage.Verify(s => s.StoreSqlQueryAsync(It.IsAny<SqlQueryEntry>()), Times.Never);
    }

    [Fact]
    public async Task A_request_of_another_host_is_left_alone()
    {
        var other = Observer(new DebugContext(), new DebugConfiguration());
        await other.StartAsync(default);
        try
        {
            var (req, _) = InRequest(); // on this test's context, not the other host's
            Run(_npgsql, "db.query.text", "select 1");

            Queries(req).Should().ContainSingle();
            await Task.Delay(100);
            _storage.Verify(s => s.StoreSqlQueryAsync(It.IsAny<SqlQueryEntry>()), Times.Once);
        }
        finally { await other.StopAsync(default); }
    }

    [Fact]
    public void A_span_that_starts_while_a_command_is_in_flight_is_skipped()
    {
        var (req, scope) = InRequest();
        SqlCapture.Enter(scope);
        Run(_npgsql, "db.query.text", "select from ef");
        SqlCapture.Leave(scope);
        Run(_npgsql, "db.query.text", "select from dapper");

        Queries(req).Should().ContainSingle().Which.Query.Should().Be("select from dapper");
    }

    [Fact]
    public void The_in_flight_count_never_goes_below_zero()
    {
        var (_, scope) = InRequest();
        SqlCapture.Leave(scope);
        SqlCapture.Enter(scope);
        SqlCapture.InFlight(scope).Should().BeTrue();
        SqlCapture.Leave(scope);
        SqlCapture.InFlight(scope).Should().BeFalse();
    }

    [Fact]
    public void Ef_commands_are_in_flight_between_executing_and_executed()
    {
        var (_, scope) = InRequest();
        var during = new List<bool>();
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var opts = new DbContextOptionsBuilder<WidgetContext>()
            .UseSqlite(conn)
            .AddInterceptors(new DebugCommandInterceptor(new ServiceCollection().BuildServiceProvider()), new FlightProbe(scope, during))
            .Options;
        using var db = new WidgetContext(opts);
        db.Database.EnsureCreated();
        db.Widgets.Count().Should().Be(0);

        during.Should().NotBeEmpty().And.OnlyContain(f => f);
        SqlCapture.InFlight(scope).Should().BeFalse();
    }

    [Fact]
    public async Task A_wrapped_command_is_in_flight_while_it_runs()
    {
        var (_, scope) = InRequest();
        SqlCapture.Attach(_storage.Object, _context, _config, null);
        try
        {
            using var raw = new SqliteConnection("DataSource=:memory:");
            var seen = false;
            raw.CreateFunction("peek", () =>
            {
                seen = SqlCapture.InFlight(scope);
                return 1L;
            });
            using var conn = raw.WithDebugDashboard();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select peek()";
            cmd.ExecuteScalar();

            seen.Should().BeTrue();
            SqlCapture.InFlight(scope).Should().BeFalse();
            await Task.Delay(50);
        }
        finally { SqlCapture.Detach(); }
    }

    [Fact]
    public void Sampling_gives_data_but_not_recorded_inside_a_request()
    {
        InRequest();
        _observer.Sample().Should().Be(ActivitySamplingResult.AllData);

        using var a = _npgsql.StartActivity("Execute")!;
        a.IsAllDataRequested.Should().BeTrue();
        a.Recorded.Should().BeFalse();
    }

    [Fact]
    public void Outside_a_request_or_while_ef_runs_the_span_isnt_asked_for()
    {
        DebugContext.Current.Value = null;
        _observer.Sample().Should().Be(ActivitySamplingResult.None);

        var (_, scope) = InRequest();
        SqlCapture.Enter(scope);
        try { _observer.Sample().Should().Be(ActivitySamplingResult.None); }
        finally { SqlCapture.Leave(scope); }
    }

    [Fact]
    public void A_command_leaves_under_the_scope_it_entered_with_even_if_the_ambient_one_changed()
    {
        var (_, scope) = InRequest();
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        using var cmd = conn.CreateCommand();
        SqlCapture.Enter(cmd);
        SqlCapture.InFlight(scope).Should().BeTrue();

        DebugContext.Current.Value = null; // Executed runs with a different ambient scope
        SqlCapture.Leave(cmd);
        SqlCapture.InFlight(scope).Should().BeFalse();

        SqlCapture.Enter(scope); // another command in flight
        SqlCapture.Leave(cmd);   // a second Leave for the first one takes nothing
        SqlCapture.InFlight(scope).Should().BeTrue();
        SqlCapture.Leave(scope);
    }

    [Fact]
    public void Other_sources_are_not_listened_to()
    {
        using var other = new ActivitySource("Something.Else");
        other.StartActivity("Execute").Should().BeNull();
    }

    [Fact]
    public async Task Turned_off_it_doesnt_listen()
    {
        await _observer.StopAsync(default);
        var off = Observer(_context, new DebugConfiguration { CaptureAdoNet = false });
        await off.StartAsync(default);

        var (req, _) = InRequest();
        Run(_npgsql, "db.query.text", "select 1");
        Queries(req).Should().BeEmpty();
    }

    private sealed class FlightProbe(RequestScope scope, List<bool> seen) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            seen.Add(SqlCapture.InFlight(scope));
            return result;
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            seen.Add(SqlCapture.InFlight(scope));
            return result;
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            seen.Add(SqlCapture.InFlight(scope));
            return result;
        }
    }
}

// Needs a real Postgres: CI starts one and sets POSTGRES_CONNECTION.
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("POSTGRES_CONNECTION")))
            Skip = "POSTGRES_CONNECTION not set";
    }
}

public class PostgresCaptureTests : IAsyncLifetime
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

    [PostgresFact]
    public async Task Dapper_on_Npgsql_is_captured_without_parameters_and_ef_queries_only_once()
    {
        (await _factory.CreateClient().GetStringAsync("/test-postgres")).Should().Be("ok");

        var storage = _factory.Services.GetRequiredService<IDebugStorage>();
        RequestEntry? req = null;
        var sw = Stopwatch.StartNew();
        while (req == null && sw.ElapsedMilliseconds < 10000)
        {
            var hit = (await storage.GetRequestsAsync(new DebugFilter { PageSize = 50 })).Items.FirstOrDefault(r => r.Path == "/test-postgres");
            if (hit != null) req = await storage.GetRequestAsync(hit.Id);
            else await Task.Delay(50);
        }
        req.Should().NotBeNull();
        var qs = req!.SqlQueries;

        var dapper = qs.Should().ContainSingle(q => q.Query.Contains("as id")).Subject;
        dapper.Parameters.Should().BeEmpty();
        dapper.StartOffsetMs.Should().NotBeNull();

        // the wrapper records this one, with its parameter, and the span listener leaves it alone
        var wrapped = qs.Should().ContainSingle(q => q.Query.Contains("as w")).Subject;
        wrapped.Parameters.Should().ContainKey("w");

        qs.Should().ContainSingle(q => q.Query.Contains("FROM \"Widgets\""),
            "EF's query comes from the interceptor, not again from the span listener");
    }
}
