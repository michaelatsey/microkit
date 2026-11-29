using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace MicroKit.Messaging.Testing;

/// <summary>One transport scenario's run: the host, the receiver it drives, the logging it can break, the clock.</summary>
internal sealed class TransportRun : IAsyncDisposable
{
    internal static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>How long a scenario waits for a condition before it fails, on a monotonic clock.</summary>
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private readonly ConformanceScenario<IMessageTransportFixture> _scenario;

    private TransportRun(
        ConformanceScenario<IMessageTransportFixture> scenario,
        MessageTransportTestContext context,
        ScenarioReceiver receiver,
        ArmableLoggerProvider logging,
        IMessageTransportTestHost host)
    {
        _scenario = scenario;
        Context = context;
        Receiver = receiver;
        Logging = logging;
        Host = host;
    }

    public MessageTransportTestContext Context { get; }

    public ScenarioReceiver Receiver { get; }

    public ArmableLoggerProvider Logging { get; }

    public IMessageTransportTestHost Host { get; }

    public FakeTimeProvider Time => Context.Time;

    public static async Task RunAsync(
        IMessageTransportFixture fixture,
        ConformanceVariant variant,
        ConformanceScenario<IMessageTransportFixture> scenario,
        Func<TransportRun, CancellationToken, Task> body,
        CancellationToken ct = default)
    {
        var receiver = new ScenarioReceiver();
        var logging = new ArmableLoggerProvider();
        var context = new MessageTransportTestContext(variant, new FakeTimeProvider(Start), receiver, logging);
        IMessageTransportTestHost host;
        try
        {
            host = await fixture.CreateHostAsync(context, ct).ConfigureAwait(false);
        }
        catch
        {
            receiver.Dispose();
            logging.Dispose();
            throw;
        }

        var run = new TransportRun(scenario, context, receiver, logging, host);
        Exception? failed = null;
        try
        {
            // A script's fault is the report whether or not the body then passed: the Redeliver the receiver answered
            // for it changes what the transport does next, so a body that fails after it blames the transport for
            // what the suite caused. The body's own failure is kept beside it.
            Exception? bodyFailed = null;
            try
            {
                await body(run, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (receiver.ScriptFault is not null)
            {
                bodyFailed = ex;
            }

            if (receiver.ScriptFault is { } fault)
            {
                throw run.ScriptFailed(fault, bodyFailed);
            }
        }
        catch (Exception ex)
        {
            failed = ex;
            throw;
        }
        finally
        {
            try
            {
                await run.DisposeAsync().ConfigureAwait(false);
            }
            catch when (failed is not null)
            {
                // The scenario's own failure is the report: a host that also fails to stop does not replace it.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Logging.Disarm();

        // The host is disposed first, which stops its loop: a held delivery then answers Unsettled because the host
        // stops — the only time a receiver may. The scripts are released only if that stop outlasts the deadline, and
        // the receiver is disposed last, so a delivery during the stop still finds it usable. Once released, the
        // disposal has one more deadline, on a monotonic clock: a host that never stops fails the run, naming what
        // was still pending, rather than hanging it.
        try
        {
            using var bound = new CancellationTokenSource();
            var disposing = Host.DisposeAsync().AsTask();
            if (await Task.WhenAny(disposing, Task.Delay(Deadline, bound.Token)).ConfigureAwait(false) != disposing)
            {
                Receiver.Release();
            }

            await bound.CancelAsync().ConfigureAwait(false);
            try
            {
                await disposing.WaitAsync(Deadline).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw Fail(
                    "disposing the host stops its consume loop",
                    $"the host's disposal still pending {Deadline.TotalSeconds:F0} s after the suite released its scripts, " +
                    $"{2 * Deadline.TotalSeconds:F0} s after it began; deliveries still in the receiver: {Receiver.Outstanding()}");
            }
        }
        finally
        {
            Receiver.Release();
            Receiver.Dispose();
            Logging.Dispose();
        }
    }

    public ConformanceException Fail(string expected, string observed, Exception? inner = null)
        => _scenario.Failure(expected, observed, inner);

    /// <summary>
    /// The failure a script's <paramref name="fault"/> makes: the fault is the inner exception, and the body's own
    /// failure after it, if any, is named and kept beside it.
    /// </summary>
    private ConformanceException ScriptFailed(Exception fault, Exception? bodyFailed)
        => bodyFailed is null
            ? Fail("the suite's receiver ran its script", $"{fault.GetType().Name}: {fault.Message}", fault)
            : Fail(
                "the suite's receiver ran its script",
                $"{fault.GetType().Name}: {fault.Message}; the scenario then failed, after the Redeliver the receiver " +
                $"answered for it: {bodyFailed.GetType().Name}: {bodyFailed.Message}",
                new AggregateException(fault, bodyFailed));

    public void Expect(bool holds, string expected, string observed)
    {
        if (!holds)
        {
            throw Fail(expected, observed);
        }
    }

    /// <summary>A message for the consumed endpoint.</summary>
    public MessageEnvelope Envelope() => new()
    {
        Id = Guid.NewGuid().ToString(),
        Source = "microkit.conformance",
        Type = Context.ContractName,
        Time = Time.GetUtcNow(),
        DataContentType = "application/json",
        Body = "{}"u8.ToArray(),
    };

    /// <summary>
    /// Observes <paramref name="messageId"/> until <paramref name="settled"/> holds, each observation bounded, against
    /// the deadline: the last observation, or the obligation's failure naming it.
    /// </summary>
    public async Task<BrokerObservation> ObservedAsync(
        string messageId, Func<BrokerObservation, bool> settled, string what, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var observed = await ObserveOnceAsync(messageId, what, ct).ConfigureAwait(false);
            if (settled(observed))
            {
                return observed;
            }

            if (Stopwatch.GetElapsedTime(started) > Deadline)
            {
                throw Fail(what, $"{observed}, still, after {Deadline.TotalSeconds:F0} s");
            }

            await Task.Delay(20, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One observation, bounded by the deadline.</summary>
    public async Task<BrokerObservation> ObserveOnceAsync(string messageId, string what, CancellationToken ct = default)
    {
        try
        {
            return await Host.ObserveAsync(messageId, ct).AsTask().WaitAsync(Deadline, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw Fail(what, $"the broker side of {messageId} could not be observed within {Deadline.TotalSeconds:F0} s");
        }
    }

    /// <summary>Waits for <paramref name="task"/>, on a monotonic deadline; its absence is the obligation's failure.</summary>
    public async Task WaitAsync(Task task, string what, CancellationToken ct = default)
    {
        try
        {
            await task.WaitAsync(Deadline, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw Fail(what, $"not within {Deadline.TotalSeconds:F0} s");
        }
    }

    /// <summary>
    /// Waits until the receiver has been entered <paramref name="deliveries"/> times for <paramref name="messageId"/>,
    /// running <paramref name="between"/> between checks — moving the clock through a pause, say.
    /// </summary>
    public async Task DeliveredAsync(string messageId, int deliveries, string what, Action? between = null, CancellationToken ct = default)
    {
        // The deadline runs per delivery: it restarts on each new one, so a scenario waiting for many deliveries
        // — one per pause — gives each the same bound.
        var started = Stopwatch.GetTimestamp();
        var seen = Receiver.EntriesOf(messageId);
        while (seen < deliveries)
        {
            if (Stopwatch.GetElapsedTime(started) > Deadline)
            {
                throw Fail(what, $"{seen} delivery(ies), none more within {Deadline.TotalSeconds:F0} s");
            }

            between?.Invoke();
            await Task.Delay(20, ct).ConfigureAwait(false);
            var now = Receiver.EntriesOf(messageId);
            if (now > seen)
            {
                seen = now;
                started = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>Waits until the receiver has returned <paramref name="returns"/> times for <paramref name="messageId"/>.</summary>
    public async Task ReturnedAsync(string messageId, int returns, string what, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        while (Receiver.ReturnsOf(messageId) < returns)
        {
            if (Stopwatch.GetElapsedTime(started) > Deadline)
            {
                throw Fail(what, $"{Receiver.ReturnsOf(messageId)} return(s) within {Deadline.TotalSeconds:F0} s");
            }

            await Task.Delay(20, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The <see cref="IEnvelopeReceiver"/> a transport scenario controls: it answers each delivery with its script, and
/// counts the deliveries and the returns per message.
/// </summary>
internal sealed class ScenarioReceiver : IEnvelopeReceiver, IDisposable
{
    private readonly ConcurrentDictionary<string, int> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _returns = new(StringComparer.Ordinal);
    private Exception? _scriptFault;
    private readonly CancellationTokenSource _released = new();

    /// <summary>
    /// The answer to a delivery: the envelope, its delivery number (1 for the first), the loop's token, and a
    /// token cancelled when the run ends, so no script outlives it.
    /// </summary>
    public Func<MessageEnvelope, int, CancellationToken, CancellationToken, Task<EnvelopeReceiveResult>> Script { get; set; }
        = static (_, _, _, _) => Task.FromResult(EnvelopeReceiveResult.Acknowledged);

    public int EntriesOf(string messageId) => _entries.GetValueOrDefault(messageId);

    public int ReturnsOf(string messageId) => _returns.GetValueOrDefault(messageId);

    /// <summary>The deliveries entered and not yet returned, per message: "none" when there is none.</summary>
    public string Outstanding()
    {
        var held = _entries
            .Select(e => (Id: e.Key, Count: e.Value - ReturnsOf(e.Key)))
            .Where(static e => e.Count > 0)
            .Select(static e => $"{e.Id} ({e.Count})")
            .ToList();
        return held.Count == 0 ? "none" : string.Join(", ", held);
    }

    public async ValueTask<EnvelopeReceiveResult> ReceiveAsync(MessageEnvelope envelope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var delivery = _entries.AddOrUpdate(envelope.Id, 1, static (_, n) => n + 1);
        try
        {
            return await Script(envelope, delivery, ct, _released.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (_released.IsCancellationRequested || ct.IsCancellationRequested)
        {
            // A receiver never throws: a script cancelled by the run's teardown or by the host's stop answers Unsettled.
            return EnvelopeReceiveResult.From(ReceiveDisposition.Unsettled, "the scenario's run is ending", ex);
        }
        catch (Exception ex)
        {
            // Nor for a script's own fault — an observation the provider failed, say: it is recorded for the run to
            // report, and the delivery is answered Redeliver, as a receiver answers a transient failure.
            Interlocked.CompareExchange(ref _scriptFault, ex, null);
            return EnvelopeReceiveResult.From(ReceiveDisposition.Redeliver, "the scenario's script failed", ex);
        }
        finally
        {
            _returns.AddOrUpdate(envelope.Id, 1, static (_, n) => n + 1);
        }
    }

    /// <summary>Releases every script still waiting, so none outlives the run.</summary>
    public void Release() => _released.Cancel();

    public void Dispose() => _released.Dispose();

    /// <summary>The first fault a script raised, or <see langword="null"/>.</summary>
    public Exception? ScriptFault => Volatile.Read(ref _scriptFault);
}

/// <summary>
/// A logging provider whose loggers throw while it is armed — every one but the generic host's own: its
/// <c>StopAsync</c> is the stop the scenario drives, and a host whose lifetime logger throws fails the stop itself,
/// whatever the transport does.
/// </summary>
internal sealed class ArmableLoggerProvider : ILoggerProvider
{
    private volatile bool _armed;

    public void Arm() => _armed = true;

    public void Disarm() => _armed = false;

    public ILogger CreateLogger(string categoryName) => new ArmableLogger(this, Spared(categoryName));

    private static bool Spared(string category)
        => category.StartsWith("Microsoft.Extensions.Hosting", StringComparison.Ordinal)
            || category.StartsWith("Microsoft.Hosting.Lifetime", StringComparison.Ordinal);

    public void Dispose()
    {
    }

    private sealed class ArmableLogger(ArmableLoggerProvider provider, bool spared) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (provider._armed && !spared)
            {
                throw new InvalidOperationException("The logging provider throws: armed by the conformance scenario.");
            }
        }
    }
}
