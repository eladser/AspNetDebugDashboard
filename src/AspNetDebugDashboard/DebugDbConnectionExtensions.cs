using System.Data.Common;
using AspNetDebugDashboard.Capture;

namespace AspNetDebugDashboard;

public static class DebugDbConnectionExtensions
{
    /// <summary>
    /// Records the commands run on this connection (Dapper or plain ADO.NET) in the dashboard,
    /// for providers that don't report them on their own. SqlClient does, so a SqlConnection
    /// doesn't need this. Returns the connection itself, unwrapped, when the dashboard isn't
    /// active, so it costs nothing outside development.
    /// </summary>
    /// <remarks>
    /// The wrapper is a plain <see cref="DbConnection"/>: code that casts it back to the
    /// provider's type (SqliteConnection, NpgsqlConnection) needs the original connection.
    /// </remarks>
    public static DbConnection WithDebugDashboard(this DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return SqlCapture.Current is null || connection is DebugDbConnection
            ? connection
            : new DebugDbConnection(connection);
    }
}
