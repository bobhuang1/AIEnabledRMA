using System.Collections.Concurrent;
using AIEnabledRma.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace AIEnabledRma.Tests;

/// <summary>
/// A throwaway PostgreSQL database for the suites that need real server behaviour.
/// </summary>
/// <remarks>
/// Both live suites carried their own copy of this: read <c>RMA_TEST_CONNECTION</c>, widen the
/// command timeout, probe the server, create the database, and drop it afterwards. The copies had
/// already drifted — one caught <see cref="NpgsqlException"/> on the drop and the other caught
/// every exception — so a fix to the provisioning applied to one of them silently left the other
/// on the old behaviour. It lives here once, and a suite only names the prefix its databases
/// should carry.
///
/// A database per test is deliberate: these suites assert on allocation, migration, and
/// persistence, and sharing one would let a leftover row from one test decide another. The
/// prefix makes a leaked database identifiable and safe to delete by hand.
/// </remarks>
internal sealed class LiveDatabase(string namePrefix, Func<RmaDbContext, Task>? template = null) : IAsyncDisposable
{
    /// <summary>
    /// The template each prefix has had prepared, once per process. A suite that hands a
    /// <c>prepare</c> delegate pays the migration and the seed once and gets a database per test by
    /// copying the template at the file level, which keeps the isolation the comment on this class
    /// describes while removing the part that cost a second per test.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> Templates = new();

    private const string ConnectionStringVariable = "RMA_TEST_CONNECTION";

    private const string DefaultAdminConnectionString =
        "Host=localhost;Port=5432;Database=postgres;Username=rmauser;Password=placeholder";

    private string _name = string.Empty;
    private string _adminConnectionString = string.Empty;

    /// <summary>The database this fixture created, for a context or a host that must reach it.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>True when the caller requires a live server and an unreachable one must fail.</summary>
    public static bool RequiresLiveDatabase() =>
        Environment.GetEnvironmentVariable("RMA_REQUIRE_LIVE_DATABASE") is { Length: > 0 } value
        && (string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

    public async Task InitializeAsync()
    {
        _adminConnectionString = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable(ConnectionStringVariable)
            ?? DefaultAdminConnectionString)
        {
            // Provisioning creates and drops a database per test. On a workstation whose
            // PostgreSQL data directory is a bind-mounted volume — the docker-compose setup this
            // repository documents — CREATE DATABASE spends tens of seconds on fsync alone, and
            // Npgsql's 30-second default command timeout cancels it mid-copy. That surfaces as
            // "Exception while reading from stream", which reads like a broken test rather than a
            // slow disk.
            CommandTimeout = 120,
        }.ConnectionString;

        try
        {
            await using var probe = new NpgsqlConnection(_adminConnectionString);
            await probe.OpenAsync();
        }
        catch (Exception ex)
        {
            // A developer without the docker-compose database running should not see a red build
            // for behaviour that is exercised correctly elsewhere. RMA_TEST_CONNECTION points
            // these suites at a real server. A gate that requires the live database sets
            // RMA_REQUIRE_LIVE_DATABASE so an unreachable server is a failure, not a skip.
            if (RequiresLiveDatabase())
            {
                throw new InvalidOperationException(
                    "RMA_REQUIRE_LIVE_DATABASE is set, but PostgreSQL is not reachable: "
                    + $"{ex.GetType().Name}: {ex.Message}",
                    ex);
            }

            Assert.Skip($"PostgreSQL is not reachable: {ex.GetType().Name}: {ex.Message}");
        }

        _name = $"{namePrefix}_{Guid.NewGuid():N}";
        ConnectionString = new NpgsqlConnectionStringBuilder(_adminConnectionString)
        {
            Database = _name,
        }.ConnectionString;

        if (template is null)
        {
            await CreateAsync(_name, source: null);
            return;
        }

        var seeded = await Templates
            .GetOrAdd(namePrefix, _ => new Lazy<Task<string>>(() => BuildTemplateAsync(namePrefix, template)))
            .Value;

        await CreateAsync(_name, seeded);
    }

    /// <summary>
    /// One database, optionally as a copy of another. <c>CREATE DATABASE ... TEMPLATE</c> copies at the
    /// file level, which on this schema is about 100 ms against the 638 ms <c>MigrateAsync</c> spends
    /// applying the migrations to an empty one.
    /// </summary>
    private async Task CreateAsync(string name, string? source)
    {
        await using var create = new NpgsqlConnection(_adminConnectionString);
        await create.OpenAsync();

        // CREATE DATABASE cannot run inside a transaction and cannot be parameterised. Both names are
        // generated here or from the suite's own prefix, so there is nothing to inject.
        await using var command = create.CreateCommand();
        command.CommandText = source is null
            ? $"CREATE DATABASE \"{name}\""
            : $"CREATE DATABASE \"{name}\" TEMPLATE \"{source}\"";
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Migrates and seeds <paramref name="prefix"/>'s template once, and returns its name. The
    /// template is left behind rather than dropped: a run that is interrupted before its last test
    /// has no better moment to remove it, and the prefix makes a leaked one identifiable.
    /// </summary>
    private async Task<string> BuildTemplateAsync(string prefix, Func<RmaDbContext, Task> prepare)
    {
        var name = $"{prefix}_template";
        var connectionString = new NpgsqlConnectionStringBuilder(_adminConnectionString)
        {
            Database = name,
            // A session left open on the template fails the copy, and a pooled one outlives the
            // context that opened it.
            Pooling = false,
        }.ConnectionString;

        await using (var drop = new NpgsqlConnection(_adminConnectionString))
        {
            await drop.OpenAsync();

            await using var command = drop.CreateCommand();
            command.CommandText = $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)";
            await command.ExecuteNonQueryAsync();
        }

        await CreateAsync(name, source: null);

        await using (var db = ContextOn(connectionString))
        {
            await prepare(db);
        }

        return name;
    }

    /// <summary>
    /// A context against the throwaway database, configured the way the host configures its own.
    /// </summary>
    /// <summary>
    /// A context on this database, optionally watching the commands it sends: a test that claims
    /// something was *not* looked up has to see the SQL, because the answer is the absence of it.
    /// </summary>
    public RmaDbContext CreateContext(params IInterceptor[] interceptors) =>
        ContextOn(ConnectionString, interceptors);

    private static RmaDbContext ContextOn(string connectionString, params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<RmaDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsAssembly(
                typeof(RmaDbContext).Assembly.FullName))
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(interceptors)
            .Options;

        return new RmaDbContext(options);
    }

    public async ValueTask DisposeAsync()
    {
        if (_name.Length == 0)
        {
            return;
        }

        try
        {
            // Pooled connections — including the host's — would keep the database busy and make
            // the drop fail.
            NpgsqlConnection.ClearAllPools();

            await using var drop = new NpgsqlConnection(_adminConnectionString);
            await drop.OpenAsync();

            await using var command = drop.CreateCommand();
            command.CommandText = $"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)";
            await command.ExecuteNonQueryAsync();
        }
        catch (Exception)
        {
            // A leaked throwaway database is untidy but must never fail an otherwise green run.
            // It carries the suite's prefix and is safe to delete by hand.
        }
    }
}
