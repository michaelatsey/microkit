using System.Diagnostics;
using System.Net.Sockets;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace MicroKit.Messaging.IntegrationTests.PostgreSql;

/// <summary>
/// One PostgreSQL container, started once and shared by every test in the
/// <see cref="PostgreSqlCollection"/>.
/// </summary>
/// <remarks>
/// <para>
/// Shared rather than per-class so the image is pulled and the server started once, and so the
/// Docker-backed tests run serially among themselves instead of contending for containers while
/// the fast SQLite tests carry on in their own collections.
/// </para>
/// <para>
/// It starts the container exactly when <see cref="DockerRequiredFactAttribute"/> lets the tests
/// run (<see cref="DockerEndpoint.ShouldRun"/>). Under CI without Docker that means the start
/// throws and the whole collection fails: by design, since CI must never skip.
/// </para>
/// </remarks>
public sealed class PostgreSqlFixture(IMessageSink diagnostics) : IAsyncLifetime
{
    /// <summary>How long the host may take to reach the server once the container reports it ready.</summary>
    internal static readonly TimeSpan ReachableDeadline = TimeSpan.FromSeconds(60);

    private PostgreSqlContainer? _container;

    /// <summary>Gets the connection string for the running container.</summary>
    public string ConnectionString =>
        _container?.GetConnectionString()
        ?? throw new InvalidOperationException(
            "The PostgreSQL container is not running. Tests using it must be marked " +
            "[DockerRequiredFact] so they are skipped when no Docker daemon answers (outside CI).");

    public async Task InitializeAsync()
    {
        // Constructed even when every test in the collection is skipped, so the same decision
        // the attribute makes has to be made here too — otherwise a machine without Docker fails
        // at fixture setup instead of skipping cleanly.
        if (!DockerEndpoint.ShouldRun)
        {
            return;
        }

        // The image goes through the constructor: the parameterless PostgreSqlBuilder() is
        // obsolete as of Testcontainers 4.x.
        _container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("microkit_messaging_tests")
            .Build();

        await _container.StartAsync();
        await ReachableFromTheHostAsync(_container.GetConnectionString());
    }

    /// <summary>
    /// Opens a connection from this host before any test runs, retrying while the server is not yet reachable.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Testcontainers' PostgreSQL wait runs <c>pg_isready --host localhost</c> inside the container, over TCP, so
    /// it passes only once the server listens after the image's initialization scripts
    /// (<c>src/Testcontainers.PostgreSql/PostgreSqlBuilder.cs:274-275</c>, testcontainers-dotnet <c>37e516e</c>).
    /// Ready inside the container is not reachable from the host: Docker Desktop publishes the port on the
    /// Windows side, and that forwarding can lag. In #135's stability runs (V8, run 9) the wait's
    /// <c>pg_isready</c> exited 2, 2, 1, then 0 at 16:21:52; the first test failed within that second with
    /// <c>Failed to connect to 127.0.0.1:55544 — Connection refused</c>, and every test of the collection
    /// after it.
    /// </para>
    /// <para>
    /// Retried only on what a server not yet reachable raises: a <see cref="SocketException"/> inside the
    /// <see cref="NpgsqlException"/> (refused, reset), and <c>57P03</c> (the server is starting up). Anything
    /// else is thrown at once. The attempts are reported as an xUnit diagnostic message, shown when the test
    /// project sets <c>diagnosticMessages</c> in its <c>xunit.runner.json</c>.
    /// </para>
    /// <para>
    /// Its limit: the forwarding can lag, or not come up at all for a container. After the D9 fix (V8, run 3) the
    /// container stayed alive from 19:20:19 to 19:21:23, its wait passed, and the host was refused for 60 s, 594
    /// attempts. The probe does not recover that case; it turns it into one clear fixture failure, bounded by
    /// <see cref="ReachableDeadline"/>, instead of every test of the collection failing. No run has shown a lag the
    /// retry outlasted; in every other run the first connection opened (1 attempt, about 100 ms).
    /// </para>
    /// </remarks>
    private async Task ReachableFromTheHostAsync(string connectionString)
    {
        var started = Stopwatch.GetTimestamp();
        var attempts = 0;
        while (true)
        {
            attempts++;
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                diagnostics.OnMessage(new DiagnosticMessage(
                    $"PostgreSqlFixture: the server answered from the host after {attempts} attempt(s), " +
                    $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms after the container reported it ready."));
                return;
            }
            catch (Exception ex) when (NotYetReachable(ex))
            {
                if (Stopwatch.GetElapsedTime(started) >= ReachableDeadline)
                {
                    throw new InvalidOperationException(
                        $"The PostgreSQL container reported ready, but the host could not reach it in {ReachableDeadline.TotalSeconds:F0} s " +
                        $"({attempts} attempt(s)); the last error: {ex.GetType().Name}: {ex.Message}",
                        ex);
                }

                await Task.Delay(100);
            }
        }
    }

    private static bool NotYetReachable(Exception exception)
    {
        if (exception is PostgresException { SqlState: "57P03" })
        {
            return true;
        }

        if (exception is not NpgsqlException)
        {
            return false;
        }

        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException)
            {
                return true;
            }
        }

        return false;
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

/// <summary>
/// Groups the Docker-backed tests so they share one container and run serially among themselves.
/// </summary>
/// <remarks>
/// Named <c>…Suite</c> rather than <c>…Collection</c>: CA1711 reserves the <c>Collection</c>
/// suffix for types that actually are collections, and this one is an xunit grouping marker.
/// </remarks>
[CollectionDefinition(Name)]
public sealed class PostgreSqlSuite : ICollectionFixture<PostgreSqlFixture>
{
    /// <summary>The collection name shared by every Docker-backed outbox test.</summary>
    public const string Name = "PostgreSql";
}
