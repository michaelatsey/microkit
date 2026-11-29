namespace MicroKit.Messaging.Local;

using MicroKit.Messaging.Bus;

/// <summary>
/// Delivers the local messages of a host with no store, one (message, consumer) entry at a time,
/// through the receive pipeline — in a scope of its own — and settles each entry by its verdict
/// (#188 D7).
/// </summary>
/// <remarks>
/// <para>
/// The settlement mirrors the in-memory transport's consume loop, per entry: success forgets it; a
/// permanent verdict, or a transient one at <see cref="LocalQueue.MaxDeliveryAttempts"/>, dead-letters
/// it; a transient one below it redelivers it; a dependency outage redelivers it after a pause,
/// uncounted; a shutdown requeues it and ends the loop. A consumer's failure redelivers that
/// consumer only: one that succeeded never runs again. No exception from one entry ends the loop:
/// each entry is settled first and logged afterwards, through <see cref="GuardedLoop.Log"/>, so a failing
/// logging provider cannot end it either — the in-memory transport worker's rule (#186).
/// </para>
/// <para>
/// Takes only singletons that do not compose the registry, and resolves the pipeline when the loop
/// starts, so an invalid composition is reported by the start validation first.
/// </para>
/// </remarks>
internal sealed class LocalQueueWorker(
    LocalQueue queue,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<LocalQueueWorker> logger)
    : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        MessageReceivePipeline pipeline;
        using (var scope = scopeFactory.CreateScope())
        {
            pipeline = scope.ServiceProvider.GetRequiredService<MessageReceivePipeline>();
        }

        // One delegate for the loop's life, never one per message.
        Func<LocalEntry, CancellationToken, ValueTask<DeliveryOutcome>> deliver =
            (entry, ct) => pipeline.DeliverLocalAsync(entry.Message, entry.ConsumerType, ct: ct);

        // Under the module's one loop guard: only a host stop ends the loop, and no log call can.
        await GuardedLoop.RunAsync(
            async ct =>
            {
                var entry = await queue.DequeueAsync(ct).ConfigureAwait(false);
                return await ProcessOneAsync(deliver, entry, ct).ConfigureAwait(false);
            },
            OnLoopFault,
            timeProvider,
            stoppingToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The delay after a fault outside any one message — the queue itself — so that a queue that
    /// keeps failing is retried, never spun on.
    /// </summary>
    private static readonly TimeSpan QueueFaultDelay = TimeSpan.FromSeconds(1);

    /// <summary>A fault of the loop itself, outside any message's verdict: reported, then retried.</summary>
    /// <param name="fault">The fault.</param>
    /// <returns>The delay before the next pass.</returns>
    internal TimeSpan OnLoopFault(Exception fault)
    {
        GuardedLoop.Log(() => LocalLogs.LoopFaulted(logger, fault, QueueFaultDelay));
        return QueueFaultDelay;
    }

    /// <summary>
    /// An unsettled delivery while the host runs (#188, review of 556bbc0). The root container
    /// cannot create a scope — disposed, or failing any other way: no service can be built until it
    /// is back — the dependency-outage path, requeued
    /// uncounted and paused, never a busy loop that dead-letters every message in milliseconds.
    /// Otherwise — a handler using a provider it captured from a disposed scope — a counted failed
    /// attempt, which dead-letters at the limit rather than pausing everything for ever.
    /// </summary>
    /// <param name="outcome">The unsettled outcome.</param>
    /// <returns>The outcome to settle.</returns>
    internal DeliveryOutcome WhileTheHostRuns(DeliveryOutcome outcome)
    {
        var reason = outcome.Reason ?? outcome.Error?.Message;
        return RootContainerDisposed()
            ? new DeliveryOutcome(DeliveryVerdict.DependencyUnavailable, outcome.Error, reason)
            : new DeliveryOutcome(DeliveryVerdict.Transient, outcome.Error, reason);
    }

    /// <summary>
    /// Whether no scope can be built. Any failure counts — another container reports its disposal
    /// with its own exception type — and none escapes: the probe runs after the message left the
    /// queue and before it is settled, so an escaping exception would lose it.
    /// </summary>
    private bool RootContainerDisposed()
    {
        try
        {
            using var probe = scopeFactory.CreateScope();
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <returns>
    /// The delay before the next message; <see langword="null"/> when the loop must stop, which only a
    /// host stop causes.
    /// </returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "No fault of one message may end the loop: it is settled as permanent while the host runs, and requeued in memory once it stops, where it ends with the process.")]
    internal async ValueTask<TimeSpan?> ProcessOneAsync(
        Func<LocalEntry, CancellationToken, ValueTask<DeliveryOutcome>> deliver, LocalEntry entry, CancellationToken stoppingToken)
    {
        DeliveryOutcome outcome;
        try
        {
            outcome = await deliver(entry, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (MessageReceivePipeline.IsShutdown(ex, stoppingToken))
        {
            outcome = new DeliveryOutcome(DeliveryVerdict.Unsettled, ex);
        }
        catch (Exception ex) when (stoppingToken.IsCancellationRequested)
        {
            // Whatever escaped, the host is stopping: a stop is never the message's failure (#135), as in the
            // in-memory transport's loop — and, as there, the fault is reported (3013), naming what happened. The
            // queue holds a message only when no store is configured (with one, a local message is an outbox row,
            // which a stop leaves to the next host's outbox loop): the entry is requeued in memory, and no next host
            // ever sees it — it ends with the process.
            outcome = new DeliveryOutcome(DeliveryVerdict.Unsettled, ex);
            GuardedLoop.Log(() => BusLogs.UnexpectedDeliveryFault(
                logger, ex, entry.Message.Id.Value.ToString(), entry.Message.EventType,
                "requeued in memory, with no store behind it: it is lost when the process ends"));
        }
        catch (Exception ex)
        {
            outcome = DeliveryOutcome.Permanent("An unexpected fault escaped the receive pipeline.", ex);
        }

        if (outcome.Verdict is DeliveryVerdict.Unsettled && !stoppingToken.IsCancellationRequested)
        {
            outcome = WhileTheHostRuns(outcome);
        }

        switch (outcome.Verdict)
        {
            case DeliveryVerdict.Succeeded:
                queue.Delivered(entry);
                return TimeSpan.Zero;

            case DeliveryVerdict.Permanent:
                var attempts = queue.FailedAttempts(entry);
                queue.DeadLetter(entry);
                GuardedLoop.Log(() => LocalLogs.DeadLettered(logger, outcome.Error, entry.Message.Id.Value, entry.Message.EventType, entry.ConsumerType, attempts, outcome.Reason));
                return TimeSpan.Zero;

            case DeliveryVerdict.Transient:
                var failed = queue.RecordFailedAttempt(entry);
                if (failed >= queue.MaxDeliveryAttempts)
                {
                    queue.DeadLetter(entry);
                    GuardedLoop.Log(() => LocalLogs.DeadLettered(logger, outcome.Error, entry.Message.Id.Value, entry.Message.EventType, entry.ConsumerType, failed, outcome.Reason));
                }
                else
                {
                    queue.Requeue(entry);
                    GuardedLoop.Log(() => LocalLogs.Redelivered(logger, entry.Message.Id.Value, entry.Message.EventType, entry.ConsumerType, failed, queue.MaxDeliveryAttempts));
                }

                return TimeSpan.Zero;

            case DeliveryVerdict.DependencyUnavailable:
                queue.Requeue(entry);
                GuardedLoop.Log(() => LocalLogs.Paused(logger, entry.Message.Id.Value, entry.Message.EventType, entry.ConsumerType, queue.DependencyUnavailableBackoff));
                return queue.DependencyUnavailableBackoff;

            default:
                // Unsettled while the host stops: requeued, count unchanged, and the loop ends — the
                // queue is in memory, so the message goes with the process.
                queue.Requeue(entry);
                return null;
        }
    }
}
