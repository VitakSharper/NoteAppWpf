using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NoteApp.Data;

namespace NoteApp.Tests.Data;

// The repository against a real SQL Server: LocalDB by default (installed with Visual Studio),
// or the server NOTEAPP_TEST_SQLSERVER names (a connection string; its database is ignored).
// Each test class gets a database of its own, built by the migrations — so they are tested
// too — and dropped afterwards. Without a reachable server the tests are skipped, not failed.
internal static class SqlServer
{
    public const string Variable = "NOTEAPP_TEST_SQLSERVER";

    public static string ServerConnectionString { get; } =
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } configured
            ? configured
            : @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=True;Connect Timeout=30";

    private static readonly Lazy<bool> Reachable = new(() =>
    {
        try
        {
            using var connection = new SqlConnection(new SqlConnectionStringBuilder(ServerConnectionString) { InitialCatalog = "master" }.ConnectionString);
            connection.Open();
            return true;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    });

    public static bool IsAvailable => Reachable.Value;
}

public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (!SqlServer.IsAvailable)
            Skip = $"No SQL Server reachable (LocalDB, or set {SqlServer.Variable}).";
    }
}

public sealed class SqlServerDatabase : IDisposable
{
    public string ConnectionString { get; } = string.Empty;

    // Every command sent, in order: what a save writes is part of what is tested.
    public CommandLog Commands { get; } = new();

    public SqlServerDatabase()
    {
        if (!SqlServer.IsAvailable)
            return;

        ConnectionString = new SqlConnectionStringBuilder(SqlServer.ServerConnectionString)
        {
            InitialCatalog = $"NoteAppTests_{Guid.NewGuid():N}"
        }.ConnectionString;

        Factory = new ContextFactory(new DbContextOptionsBuilder<NoteDbContext>()
            .UseSqlServer(ConnectionString)
            .AddInterceptors(Commands)
            .Options);

        using var context = Factory.CreateDbContext();
        context.Database.Migrate();
    }

    public IDbContextFactory<NoteDbContext> Factory { get; } = null!;

    public void Dispose()
    {
        if (!SqlServer.IsAvailable)
            return;

        using var context = Factory.CreateDbContext();
        context.Database.EnsureDeleted();
    }

    private sealed class ContextFactory(DbContextOptions<NoteDbContext> options) : IDbContextFactory<NoteDbContext>
    {
        public NoteDbContext CreateDbContext() => new(options);
    }
}

public sealed class CommandLog : DbCommandInterceptor
{
    private readonly List<string> _texts = [];

    public IReadOnlyList<string> Since(int mark)
    {
        lock (_texts)
            return _texts.Skip(mark).ToList();
    }

    public int Mark()
    {
        lock (_texts)
            return _texts.Count;
    }

    private void Record(DbCommand command)
    {
        lock (_texts)
            _texts.Add(command.CommandText);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }
}
