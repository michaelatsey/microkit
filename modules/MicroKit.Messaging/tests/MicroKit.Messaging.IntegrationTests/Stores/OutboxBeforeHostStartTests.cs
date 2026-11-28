namespace MicroKit.Messaging.IntegrationTests.Stores;

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>
/// One host, a real EF outbox on SQLite, and the in-memory transport (#187): a contract row staged
/// before the host starts is dispatched by the outbox worker once it starts, and reaches the host's
/// own handler through its endpoint — bound at start, before the outbox worker runs.
/// </summary>
public sealed class OutboxBeforeHostStartTests
{
    [Fact]
    public async Task AnOutboxRowStagedBeforeHostStart_IsDeliveredOnceTheHostStarts()
    {
        // A named in-memory database with a shared cache: each context opens a connection of its own — the outbox
        // loop, the guarded attempt, the inbox loop and the test's reads run concurrently, and a SqliteConnection
        // is not thread-safe — and this one keeps the database alive for the test.
        var database = $"Data Source=outbox-before-start-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(database);
        await keepAlive.OpenAsync();
        var received = new ConcurrentQueue<Guid>();

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton(received);
        builder.Services.AddDbContext<TestMessagingDbContext>(o => o.UseSqlite(database));
        builder.Services.AddMicroKitMessaging(bus =>
        {
            bus.ServiceName = "tests.outbox-before-start";
            bus.Publishes<StagedBeforeStart>();
            bus.AddHandler<StagedBeforeStartHandler>();
            bus.UseEntityFrameworkOutbox<TestMessagingDbContext>();
            bus.UseInMemoryTransport();
            bus.Configure(o =>
            {
                o.Outbox.PollingInterval = TimeSpan.FromMilliseconds(50);
                o.Outbox.MaxPollingInterval = TimeSpan.FromMilliseconds(100);

                // A guarded attempt recorded Failed is retried by the store's inbox loop: it polls as fast
                // as the outbox, so a retry falls inside the test's window.
                o.Inbox.PollingInterval = TimeSpan.FromMilliseconds(50);
                o.Inbox.MaxPollingInterval = TimeSpan.FromMilliseconds(100);
            });
        });
        using var host = builder.Build();

        var id = Guid.NewGuid();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestMessagingDbContext>();
            await context.Database.EnsureCreatedAsync();

            // Outbox by enlistment (#188): the bus adds the row, the caller's save commits it.
            await scope.ServiceProvider.GetRequiredService<IMessageBus>()
                .PublishAsync(new StagedBeforeStart(id));
            await context.SaveChangesAsync();
        }

        await host.StartAsync();
        try
        {
            // One deadline, on a monotonic clock, for both conditions. The handler and the outbox loop's settlement
            // run concurrently — the transport hands the envelope to the consume loop during the dispatch — so the
            // row may still be Processing when the handler has run: a test reading it then read it unsettled (#135).
            var started = Stopwatch.GetTimestamp();
            var deadline = TimeSpan.FromSeconds(10);
            while (received.IsEmpty && Stopwatch.GetElapsedTime(started) < deadline)
            {
                await Task.Delay(20);
            }

            received.ToArray().ShouldBe([id], "the staged row reached the handler, once");

            OutboxMessage row;
            while (true)
            {
                await using var check = host.Services.CreateAsyncScope();
                row = await check.ServiceProvider.GetRequiredService<TestMessagingDbContext>()
                    .OutboxMessages.AsNoTracking().SingleAsync();
                if (row.Status is OutboxMessageStatus.Published or OutboxMessageStatus.Failed
                    || Stopwatch.GetElapsedTime(started) >= deadline)
                {
                    break;
                }

                await Task.Delay(20);
            }

            row.Status.ShouldBe(OutboxMessageStatus.Published, "the outbox loop settles the dispatched row");
            received.ToArray().ShouldBe([id], "and the handler received it once, the settlement included");
        }
        finally
        {
            await host.StopAsync();
        }
    }
}

[MessageContract("tests.outbox.staged-before-start")]
internal sealed record StagedBeforeStart(Guid Id) : IIntegrationEvent;

internal sealed class StagedBeforeStartHandler(ConcurrentQueue<Guid> received) : IMessageHandler<StagedBeforeStart>
{
    public ValueTask HandleAsync(StagedBeforeStart message, MessageContext context, CancellationToken ct = default)
    {
        received.Enqueue(message.Id);
        return ValueTask.CompletedTask;
    }
}
