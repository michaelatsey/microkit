using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MicroKit.Messaging.IntegrationTests.Stores;

/// <summary>
/// EF Core logs an inbox attempt's transaction through the host's logging, on its own category: as the attempt's
/// scope ends, it disposes — and rolls back — an uncommitted attempt's transaction, and after a commit it reports
/// the commit. A logging provider that throws there must not decide the attempt's outcome (#135, finding 8 of the
/// review of d150bd5): the provider here throws on <see cref="TransactionCategory"/> only, once, at the one event a
/// test names, armed by the handler — so the attempt begins as any other, and the batch's own settlement after it
/// is not the subject.
/// </summary>
public sealed class InboxDisposalLoggingTests
{
    private const string TransactionCategory = "Microsoft.EntityFrameworkCore.Database.Transaction";

    [Fact]
    public Task AHandlerThrowingPermanently_IsDeadLettered_NotRetried_WhenTheTransactionsLoggerThrowsAtItsDisposal()
        => Task.Run(async () =>
        {
            await using var host = await LoggingHost.StartAsync<PermanentHandler, PermanentEvent>(RelationalEventId.TransactionDisposed.Id);

            var result = await host.Receiver.ReceiveAsync(Envelope("tests.disposal-logging.permanent.v1", new PermanentEvent(Guid.NewGuid())));

            host.Logs.ThrownAt.ShouldContain(RelationalEventId.TransactionDisposed.Id, "the control: the disposal's log threw");
            result.Disposition.ShouldBe(ReceiveDisposition.Acknowledge, "the failure is recorded on its row");
            var row = await host.SingleRowAsync();
            row.Status.ShouldBe(InboxMessageStatus.Failed);
            row.DeadLettered.ShouldBeTrue("a PermanentMessageException dead-letters, whatever a logger does at the scope's end");
            row.RetryCount.ShouldBe(0, "a permanent verdict counts no attempt");
            row.NextRetryAtUtc.ShouldBeNull("never retried");
        });

    /// <summary>
    /// A retry the host stops mid-handler is released with its attempt count unchanged. The delivery path is not the
    /// subject: there, the verification read after the attempt runs under the cancelled token and ends it unsettled
    /// whatever the attempt threw, so only the retry path exposes the disposal's fault.
    /// </summary>
    [Fact]
    public Task ARetryStoppedByTheHost_IsReleased_WithItsAttemptCountUnchanged_WhenTheTransactionsLoggerThrowsAtItsDisposal()
        => Task.Run(async () =>
        {
            await using var host = await LoggingHost.StartAsync<StoppedHandler, StoppedEvent>(RelationalEventId.TransactionDisposed.Id);
            using var stopping = new CancellationTokenSource();
            StoppedHandler.Stopping = stopping;
            await host.SeedFailedRowAsync<StoppedHandler, StoppedEvent>(new StoppedEvent(Guid.NewGuid()), retryCount: 1);

            await using var batch = host.CreateAsyncScope();
            var result = await batch.ServiceProvider.GetRequiredKeyedService<IInboxProcessor>(LoggingHost.Store)
                .ProcessBatchAsync(100, stopping.Token);

            host.Logs.ThrownAt.ShouldContain(RelationalEventId.TransactionDisposed.Id, "the control: the disposal's log threw");
            result.Claimed.ShouldBe(1);
            result.Released.ShouldBe(1, "a host stop is never a failure");
            result.Retried.ShouldBe(0);
            var row = await host.SingleRowAsync();
            row.Status.ShouldBe(InboxMessageStatus.Failed, "released: back to awaiting its retry");
            row.RetryCount.ShouldBe(1, "no attempt counted");
            row.DeadLettered.ShouldBeFalse();
            row.ClaimToken.ShouldBeNull("the claim is given back");
        });

    [Fact]
    public Task ASuccessfulAttempt_IsProcessedAndAcknowledgedOnce_WhenTheTransactionsLoggerThrowsAfterItsCommit()
        => Task.Run(async () =>
        {
            // The log after the commit landed. A log before it (the savepoint SaveChanges creates, the committing one)
            // fails the attempt before anything commits, which the store cannot tell from any other fault of its
            // operation: the attempt is rolled back and counted, as for any fault.
            await using var host = await LoggingHost.StartAsync<SucceedingHandler, SucceedingEvent>(RelationalEventId.TransactionCommitted.Id);

            var result = await host.Receiver.ReceiveAsync(Envelope("tests.disposal-logging.succeeding.v1", new SucceedingEvent(Guid.NewGuid())));

            host.Logs.ThrownAt.ShouldContain(RelationalEventId.TransactionCommitted.Id, "the control: the log after the commit threw");
            result.Disposition.ShouldBe(ReceiveDisposition.Acknowledge, "the commit landed, and the verification read its row");
            var row = await host.SingleRowAsync();
            row.Status.ShouldBe(InboxMessageStatus.Processed);
            row.RetryCount.ShouldBe(0);
            SucceedingHandler.Runs.ShouldBe(1, "once: the attempt is not replayed");
        });

    /// <summary>
    /// The store's two disposal forms, the synchronous one included — the container calls it for a scope disposed
    /// synchronously, which no host test above reaches — swallow the fault and leave the attempt rolled back: the
    /// connection holds no transaction, and the row the attempt saved inside it is gone.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Dispose_WhenTheTransactionsLoggerThrows_DoesNotThrow_AndTheAttemptIsRolledBack(bool asynchronously)
        => Task.Run(async () =>
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            var logs = new ThrowingTransactionLogs(RelationalEventId.TransactionDisposed.Id);
            using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
            await using var context = new TestMessagingDbContext(
                new DbContextOptionsBuilder<TestMessagingDbContext>().UseSqlite(connection).UseLoggerFactory(loggerFactory).Options);
            await context.Database.EnsureCreatedAsync();
            var store = new EfInboxStore<TestMessagingDbContext>(context, TimeProvider.System);

            await store.BeginAsync();
            await store.EnlistProcessedAsync(new InboxMessage
            {
                RowId = Guid.NewGuid(),
                MessageId = MessageId.New(),
                ConsumerType = "MicroKit.Test.TestHandler, MicroKit.Test",
                EventType = "MicroKit.Test.TestEvent, MicroKit.Test",
                Payload = "{}",
                Status = InboxMessageStatus.Processed,
                ReceivedAtUtc = DateTimeOffset.UtcNow,
            });
            await context.SaveChangesAsync();
            logs.Armed = true;

            if (asynchronously)
            {
                await Should.NotThrowAsync(async () => await store.DisposeAsync());
            }
            else
            {
                Should.NotThrow(store.Dispose);
            }

            logs.ThrownAt.ShouldBe([RelationalEventId.TransactionDisposed.Id], "the control: the disposal's log threw");
            await using var probe = new TestMessagingDbContext(
                new DbContextOptionsBuilder<TestMessagingDbContext>().UseSqlite(connection).Options);
            (await probe.InboxMessages.AsNoTracking().CountAsync())
                .ShouldBe(0, "rolled back: a transaction still pending on the connection would refuse this read");
        });

    private static MessageEnvelope Envelope<T>(string type, T message) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Source = "tests.disposal-logging",
        Type = type,
        Time = DateTimeOffset.UtcNow,
        DataContentType = "application/json",
        Headers = new Dictionary<string, string>(StringComparer.Ordinal),
        Body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, JsonSerializerOptions.Web)),
    };

    private sealed class LoggingHost : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _provider;

        private LoggingHost(SqliteConnection connection, ServiceProvider provider, ThrowingTransactionLogs logs)
        {
            _connection = connection;
            _provider = provider;
            Logs = logs;
        }

        public ThrowingTransactionLogs Logs { get; }

        public static MessageStoreKey Store { get; } = EntityFrameworkOutbox.KeyOf<TestMessagingDbContext>();

        public IEnvelopeReceiver Receiver => _provider.GetRequiredService<IEnvelopeReceiver>();

        public AsyncServiceScope CreateAsyncScope() => _provider.CreateAsyncScope();

        /// <summary>A row a first delivery failed, awaiting its retry: due now, unclaimed.</summary>
        public async Task SeedFailedRowAsync<THandler, TEvent>(TEvent message, int retryCount)
            where TEvent : IIntegrationEvent
        {
            await using var scope = _provider.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<TestMessagingDbContext>();
            context.InboxMessages.Add(new InboxMessage
            {
                RowId = Guid.NewGuid(),
                MessageId = MessageId.New(),
                ConsumerType = MessageConsumerKey.Of(typeof(THandler)),
                EventType = typeof(TEvent).AssemblyQualifiedName!,
                Payload = JsonSerializer.Serialize(message, JsonSerializerOptions.Web),
                Status = InboxMessageStatus.Failed,
                RetryCount = retryCount,
                ReceivedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            });
            await context.SaveChangesAsync();
        }

        /// <param name="throwsAt">The transaction event the armed provider throws at, once.</param>
        public static async Task<LoggingHost> StartAsync<THandler, TEvent>(int throwsAt)
            where THandler : class, IMessageHandler<TEvent>
            where TEvent : IIntegrationEvent
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            var logs = new ThrowingTransactionLogs(throwsAt);

            var services = new ServiceCollection();
            services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
            services.AddSingleton(logs);
            services.AddDbContext<TestMessagingDbContext>(o => o.UseSqlite(connection));
            services.AddMicroKitMessaging(bus =>
            {
                bus.ServiceName = "tests.disposal-logging";
                bus.UseEntityFrameworkOutbox<TestMessagingDbContext>();
                bus.AddHandler<THandler>();
            });
            var provider = services.BuildServiceProvider();
            await using (var schema = provider.CreateAsyncScope())
            {
                await schema.ServiceProvider.GetRequiredService<TestMessagingDbContext>().Database.EnsureCreatedAsync();
            }

            return new LoggingHost(connection, provider, logs);
        }

        public async Task<InboxMessage> SingleRowAsync()
        {
            await using var read = _provider.CreateAsyncScope();
            return await read.ServiceProvider.GetRequiredService<TestMessagingDbContext>().InboxMessages.AsNoTracking().SingleAsync();
        }

        public async Task<int> RowCountAsync()
        {
            await using var read = _provider.CreateAsyncScope();
            return await read.ServiceProvider.GetRequiredService<TestMessagingDbContext>().InboxMessages.AsNoTracking().CountAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Logs.Armed = false;
            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    /// <summary>Throws once, at one event of EF Core's transaction category, once armed; every other log is silent.</summary>
    private sealed class ThrowingTransactionLogs(int throwsAt) : ILoggerProvider
    {
        private volatile bool _armed;

        public int ThrowsAt { get; } = throwsAt;

        public bool Armed
        {
            get => _armed;
            set => _armed = value;
        }

        public ConcurrentQueue<int> Thrown { get; } = new();

        public IReadOnlyCollection<int> ThrownAt => Thrown;

        public ILogger CreateLogger(string categoryName)
            => string.Equals(categoryName, TransactionCategory, StringComparison.Ordinal) ? new Logger(this) : NullLogger.Instance;

        public void Dispose()
        {
        }

        private sealed class Logger(ThrowingTransactionLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (owner.Armed && eventId.Id == owner.ThrowsAt)
                {
                    owner.Armed = false;
                    owner.Thrown.Enqueue(eventId.Id);
                    throw new InvalidOperationException($"the logging provider is down (event {eventId.Id})");
                }
            }
        }
    }

    [MessageContract("tests.disposal-logging.permanent")]
    private sealed record PermanentEvent(Guid Id) : IIntegrationEvent;

    private sealed class PermanentHandler(ThrowingTransactionLogs logs) : IMessageHandler<PermanentEvent>
    {
        public ValueTask HandleAsync(PermanentEvent message, MessageContext context, CancellationToken ct = default)
        {
            logs.Armed = true;
            throw new PermanentMessageException("the message can never be handled");
        }
    }

    [MessageContract("tests.disposal-logging.stopped")]
    private sealed record StoppedEvent(Guid Id) : IIntegrationEvent;

    private sealed class StoppedHandler(ThrowingTransactionLogs logs) : IMessageHandler<StoppedEvent>
    {
        public static CancellationTokenSource? Stopping { get; set; }

        public async ValueTask HandleAsync(StoppedEvent message, MessageContext context, CancellationToken ct = default)
        {
            logs.Armed = true;
            await Stopping!.CancelAsync();
            ct.ThrowIfCancellationRequested();
        }
    }

    [MessageContract("tests.disposal-logging.succeeding")]
    private sealed record SucceedingEvent(Guid Id) : IIntegrationEvent;

    private sealed class SucceedingHandler(ThrowingTransactionLogs logs) : IMessageHandler<SucceedingEvent>
    {
        private static int _runs;

        public static int Runs => Volatile.Read(ref _runs);

        public ValueTask HandleAsync(SucceedingEvent message, MessageContext context, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _runs);
            logs.Armed = true;
            return ValueTask.CompletedTask;
        }
    }
}
