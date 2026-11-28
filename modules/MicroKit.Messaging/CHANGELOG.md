# Changelog — MicroKit.Messaging

## [Unreleased] — the store and transport conformance in MicroKit.Messaging.Testing (#135)

### Added

- **`MicroKit.Messaging.Testing`**, a new package: the conformance suites a store or transport provider
  runs, from any test framework. It references no test framework, assertion or mocking library and no
  EF Core. A scenario (`ConformanceScenario<TFixture>`) has a name, an obligation and the capabilities it
  needs; `RunAsync(fixture, variant, ct)` returns `ConformanceResult.Passed`, or a result whose `NotApplicable` names a
  capability the fixture declares missing, and a broken obligation throws `ConformanceException`
  (`Scenario`, `Obligation`, `Expected`, `Observed`).
- **The store conformance, `MessageStoreConformance`** (46 scenarios): the claim — atomic under
  concurrency, bounded, in dispatch order, its lease, its endpoint, tenant, consumer and pair filters,
  never a row with no tenant left out — fenced settlement, the inbox guard, the dead-letter list oldest
  first, requeue and parking, retention, disposal, the commit signal, partitioned instances. A provider
  implements `IMessageStoreFixture` (`CreateHostAsync` → `IMessageStoreTestHost`) over the
  `MessageStoreTestContext` the suite hands it; the capabilities are
  `StoreCapabilities.PartitionedStore` and `StoreCapabilities.ConcurrentWriteTransactions`.
- **The transport conformance, `MessageTransportConformance`** (11 scenarios): nothing settled while the
  receiver is outstanding, each `ReceiveDisposition` mapped to its broker operation, a pause never
  counted as a delivery attempt (paused `DeliveryBudget` + 1 times, never dead-lettered), a delivery settled
  at most once — even when a step after the settlement throws — a delivery interrupted by a host stop
  held for the next host, even when every logger but the generic host's own throws, `SendAsync`
  returning only once the broker holds the message, a message sent before the loop starts delivered once
  it does. A provider implements `IMessageTransportFixture` (`CreateHostAsync` →
  `IMessageTransportTestHost`, reporting a `BrokerObservation` per message) over the
  `MessageTransportTestContext` the suite hands it; the endpoint runs one delivery in flight, and declares a
  `DeliveryBudget` between 1 and 100. The capability is `TransportCapabilities.FaultAfterSettlement`. The
  suite's receiver never throws: a fault of a scenario's own script, such as an observation the provider
  failed, is answered `Redeliver` and is the scenario's failure, whether or not its body then passed.
  Teardown stops the host before it releases the scripts, and a host whose disposal never ends fails the
  run, naming what was still pending. A `ConformanceCapability` needs a name.
- The EF Core store passes the store conformance on PostgreSQL under four variants — default,
  `UseRelationalNulls()`, `EnableRetryOnFailure()`, `NoTracking` — and on SQLite, where the lease lost
  mid-attempt is not run (`ConcurrentWriteTransactions` declared missing). The in-memory transport passes
  the transport conformance through a bridge — its consume loop does not call `IEnvelopeReceiver` (#222) —
  where at most once after a fault following the settlement is not run (`FaultAfterSettlement` declared
  missing).

### Fixed

- **A delivery interrupted by a host stop is no longer dead-lettered when a logging provider throws.** Every
  log call of the receive pipeline was unguarded: a throwing logger made `MessageReceivePipeline.DeliverAsync`
  throw, and the in-memory consume loop settled the escaped fault as permanent. A delivery stopped mid-handler
  was dead-lettered instead of being left for the next host, and a transient handler failure was dead-lettered
  instead of redelivered. The pipeline, and the store-instance mapping it consults for a partitioned store, now
  log through a logger that cannot throw, so `IEnvelopeReceiver.ReceiveAsync` keeps its promise that every
  outcome is a disposition; and `InMemoryTransportWorker` and the local queue's `LocalQueueWorker` leave a
  delivery the host stop interrupted unsettled, whatever escaped (case 2 of #135's 2026-11-10 comment).
- **A logger can no longer decide an attempt's outcome as the attempt's scope ends, in either EF store.** Two
  logs run there, and a logging provider that threw in either replaced the handler's own exception: a permanent
  failure was retried as transient, and a retry the host stop interrupted was counted as a failed attempt.
  - `EfOutboxStore`'s unsaved and discarded enlistment logs (4000, 4001) now swallow the provider's fault.
  - `EfInboxStore`'s disposal of the attempt's transaction, which EF Core logs on
    `Microsoft.EntityFrameworkCore.Database.Transaction`, can no longer throw either, and it logs nothing of its
    own.

  A log after the commit leaves the outcome right: the attempt's row is read, and the attempt is not replayed. A
  log EF Core writes before the commit still fails that attempt, as any fault of its operation does: it is rolled
  back and retried. `LocalQueueWorker` also reports (3013) the fault that escapes a delivery the host stop
  interrupted, as the in-memory transport's loop does.

## [Unreleased] — the inbox back-off is held per consumer and tenant (#210)

### Breaking

- **`IInboxProcessorStore.ClaimBatchAsync(int batchSize, TimeSpan leaseDuration, InboxClaimExclusions excluded,
  CancellationToken ct = default)`** (store SPI) replaces the overload taking `IReadOnlyList<string>
  excludedTenants`. One signature, no default implementation. A store provider leaves out the rows of the
  consumers in `excluded.ConsumerTypes` that have a tenant, and the rows of each (consumer, tenant) pair in
  `excluded.Pairs`; never a row with no tenant. An empty tenant id is a tenant. `InboxClaimExclusions.None`,
  shared, leaves nothing out. A provider may match a pair on `ConsumerType + U+001F + TenantId`, as the EF
  store does, under a collation that compares U+001F as a character.
- **`MessageConsumerKey.Of`** throws `ArgumentException` for a key containing U+001F (unit separator), and
  the **`LocalConsumer`** constructor refuses such a `ConsumerType`: a handler whose key contains it fails
  at registration, a consumer source's when it is read. No C# type name contains U+001F: a key gets one
  only from an assembly name or a consumer source's own name.
  `MessageConsumerKey.FromAssemblyQualifiedName` is unchanged.

### Added

- **`InboxClaimExclusions`** (store SPI): what an inbox claim leaves out, the consumers in consumer-wide
  back-off and the (consumer, tenant) pairs in back-off.
- **`microkit.inbox.consumers.backoff`**, an up-down counter (`{consumer}`, tag `store.key`, and
  `store.instance` as for the tenants counter): the consumers in consumer-wide back-off not recovered, by
  the tenants counter's rule. A consumer held for every tenant leaves its pairs to age out with no attempt,
  so the tenants counter alone reads 0 while it is still down.
- Event **2015** (`Warning`): a consumer entered consumer-wide back-off in a store's inbox, with the store,
  the consumer and the end of the back-off; at most once per entry — not when the deferred row of the
  delivery that caused it cannot be written, nor when the retry batch that caused it cannot be settled.

### Changed

- The inbox back-off is held per (store or instance, consumer, tenant): a success of a consumer for a
  tenant clears that pair only, so another consumer's success no longer cuts a consumer's back-off short,
  and a consumer's failure no longer holds the tenant's other consumers. A consumer that fails for a second
  tenant new to it, with no success of its own since, waits for every tenant without pausing the
  transport, when that failure is not the store probe failing: another consumer succeeded since, or the tenant already failed for another consumer; only its own success clears it. That
  verdict is no evidence against the store: the tenants only it failed for leave the store probe's count.
  The store probe trips on two counted verdicts since the last success or the last store-wide back-off, unless the only consumer that
  failed since then, apart from consumers held for every tenant since, was held for every tenant before and is still on record — until its success, or until its
  back-off has been over for a whole ceiling: it is then held again, so its backlog filling a retry batch
  on its own, the store suspected or not, no longer abandons the batch; two consumers failing for two
  tenants with no success between still back the store off. Two failures of one consumer on
  record are read as its own while no other consumer failed since the last success or the last store-wide
  back-off, apart from consumers held for every tenant since. At each
  consumer's first dependency verdict in a retry batch that holds it, the rows not yet attempted are
  ordered again, alternating between consumers, those not known to fail first, so a consumer's held backlog heading the claim no longer
  abandons the batch before the other consumers' rows when one of them succeeds in between. Two counted verdicts before any success, outside that exemption, still pause the transport
  and abandon the retry batch, as before.
- `microkit.inbox.tenants.backoff` counts a tenant while at least one of its (consumer, tenant) pairs has
  not recovered; its name, unit and tags are unchanged.
- Event 2013 names the consumer, and is reported per (consumer, tenant). Event 2014 keeps its id, level and
  parameters; its text says the delivery's consumer is in back-off for that tenant, or for every tenant.
- The EF inbox claim leaving one pair out reads what the tenant claim leaving that tenant out read — the
  same plan and buffers — plus a key comparison per row read: about 40% more execution time with 20,000
  held rows on PostgreSQL, paid once per batch while something is held. With 100 pairs held the planner
  took a bitmap scan and read 13% more buffers. With nothing excluded its SQL is unchanged.

## [Unreleased] — a commit wakes its store's outbox loop (#215)

### Added

- **`IOutboxCommitSignal`** (store SPI): a store provider reports that rows of a store were committed in
  its scope, and the engine wakes the outbox loop that drains them — the store's, or the instance's of a
  partitioned store. The EF store calls it when a scope that saved a row ends, its guarded attempt, if
  any, committed. The first publication or local delivery after a quiet period no longer waits up to
  `Outbox.MaxPollingInterval`.
- A wake cuts only the wait after an empty or a partial batch, and starts a claim no sooner than
  `Outbox.PollingInterval` after the previous claim began, to the timer's precision; it never cuts a
  back-off. No new log, metric or option.

### Changed

- Event 4001 (`Debug`) names both cases a detached row covers: discarded with the work it announced, or
  saved and then cleared from the change tracker — published at the next poll if its save committed,
  and not woken.

## [Unreleased] — the engine drains a dynamic set of store instances (#191)

### Added

- **Partitioned stores.** `MessageStoreBuilder.PartitionedBy<TSource, TInitializer>()` — and
  `EntityFrameworkOutboxBuilder.PartitionedBy<TSource, TInitializer>()` — makes a store partitioned: the
  engine drains the instances (`MessageStoreInstance`) its source supplies at runtime, a database per
  tenant or per shard, each with its own four loops and its own back-off. A store configured without it
  is single and drains as before: same keys, same tags, same logs.
- **`IMessageStoreInstanceSource`**: `GetInstances()`, `GetChangeToken()` and `TryGetInstance(MessageContext, out
  MessageStoreInstance?)` — a snapshot, a change token, and a delivery's instance. The engine reconciles
  from the snapshot on each change; a snapshot that throws or names an instance twice is logged (1407,
  1408) and ignored.
- **`IMessageStoreInstanceInitializer`**: prepares every scope the engine opens for an instance — loops,
  dispatch, deliveries, attempts — before its `DbContext` is built, and before the
  `IMessageScopeInitializer`s.
- **`MessageStoreBuilder.AddInstanceCheck`**: a check a partitioned store runs once, in the prepared scope
  of its first instance. The EF store's model check runs there for a partitioned store; problems are
  logged at Critical (1409) and no instance of the store drains until a restart.
- **`StoreInstanceOptions`** (`MessagingOptions.Instances`, section `MicroKit:Messaging:Instances`):
  `MaxConcurrentBatches` (16), one FIFO gate bounding the outbox and inbox batches in progress across
  every instance — a single store never enters it; `TagInstances` (off), adding `store.instance` to every
  instrument tagged `store.key`. Off, a partitioned store reports one series per `store.key` and
  `endpoint`, its back-off counters summed over its instances.
- Events 1404–1416: an instance started, removed, released; its source failed or named an instance twice;
  its store refused at its check; a delivery mapped to no instance drained here (a counted failure, never a
  pause); an instance's loop failures, each with `{Store}` and `{Instance}`; an instance that could not
  start (1415); and a delivery its source could not map (1416).

## [Unreleased] — an endpoint's or a tenant's outage is observed through metrics (#126)

### Added

- **The outbox's meter, `MessagingDiagnostics.OutboxMeterName`** (`MicroKit.Messaging.Outbox`), every
  instrument tagged `store.key` and `endpoint` (`transport` or `local`):
  `microkit.outbox.messages.settled` (counter, tag `outcome`: `published`, `retry`, `dead_letter`,
  `deferred`; at least once: a partial settlement (1007) counts its whole batch),
  `microkit.outbox.dispatch.delay` (histogram in seconds, from the row's staging to its endpoint taking
  it), and the observable up-down counters `microkit.outbox.endpoints.backoff` (1 while an endpoint has
  not recovered) and `microkit.outbox.tenants.backoff` (the tenants on it that have not).
- **`microkit.inbox.tenants.backoff`** on the inbox meter: an observable up-down counter, tag
  `store.key`, of the tenants that have not recovered on each store's inbox.
- An endpoint's or a tenant's outage is observed as a back-off counter above zero for as long as it lasts,
  not through a log level: each counts 1 from a down verdict until a success, or until a ceiling plus
  `MaxPollingInterval` after its back-off ended with no new attempt. A host subscribes with
  `AddMeter(MessagingDiagnostics.OutboxMeterName)`; the README lists each instrument and the alert it
  serves.

## [Unreleased] — one tenant's failures no longer stall a store (#124)

### Breaking

- **Store providers: `IOutboxAdminStore.DeadLetterPendingAsync(string tenantId, string reason, ct)`
  and `IInboxAdminStore.DeadLetterPendingAsync(string tenantId, string reason, ct)`**, with no default
  implementation: a store must implement both. Each dead-letters, in one set-based statement, one
  tenant's rows that wait and that no loop holds — the outbox's `Pending` rows, the inbox's `Failed`
  and `Received` rows, not dead-lettered and with no claim token — with the reason as their error text,
  and returns the count. The way back is `GetDeadLetteredAsync` and `RequeueAsync`. The EF store
  implements both.
- **Store providers: `IOutboxProcessorStore.ClaimBatchAsync(batchSize, lockDuration, OutboxEndpoints
  excluded, IReadOnlyList<string> excludedTransportTenants, IReadOnlyList<string> excludedLocalTenants,
  ct)`** and **`IInboxProcessorStore.ClaimBatchAsync(batchSize, leaseDuration, IReadOnlyList<string>
  excludedTenants, ct)`** are each the one claim signature, with no default implementation. A store
  must leave out the listed tenants' rows — in the outbox, a tenant's transport rows or its local rows,
  per list — and never a row whose `TenantId` is null: a plain `NOT IN` over the nullable column leaves
  those out under SQL null semantics. A store that ignores the lists re-defers a held tenant's whole
  backlog, a batch at a time, each time its back-off ends. Empty lists leave nothing out. The EF store
  sends each list as one array parameter (`EF.Parameter`), so the SQL text does not change with the
  number of tenants, and adds no predicate for an empty list.

### Changed

- **A down verdict on a row with a tenant backs off that tenant, not the endpoint.** An outbox row
  whose dispatcher cannot be activated, or whose transport throws `OutboxTransportUnavailableException`,
  defers that tenant's rows of the endpoint to the end of the tenant's back-off — the endpoint's curve,
  no retry consumed — and the other tenants' rows are dispatched. The endpoint backs off for every
  tenant only when the probe fails: a second tenant down before any success. While a tenant is in
  back-off, a batch attempts the rows of tenants not known to fail first, and the claim leaves that
  tenant's rows of the endpoint out, as a down endpoint's are. Event 1011 (`Warning`) reports, per
  batch and tenant, what waits. A row with no tenant keeps #188's endpoint behaviour.
- **Inbox retries**: an `InboxDependencyUnavailableException` on a retry of a tenant's row defers that
  tenant's rows of the batch, attempt count unchanged, and leaves that tenant out of the retry claims
  until its back-off ends; the batch goes on. It is abandoned as before
  only when the probe fails, for a row with no tenant, or when the store is unreachable.
- **New deliveries with a store**: the same exception for a delivery with a tenant writes its row
  `Failed`, no attempt counted, due at the end of the tenant's back-off, and acknowledges the delivery
  once that row has committed, instead of pausing the transport; a later delivery of that tenant is
  written the same way without running its handler. The transport still pauses and redelivers for a
  delivery with no tenant, when the store is unreachable, and when the probe fails. Local deliveries
  keep the outbox's rule. Events 2013 (`Warning`) and 2014 (`Debug`).

### Fixed

- **An error text cut to its column no longer ends on half of a surrogate pair** (an emoji, say,
  across the limit). Npgsql's strict UTF-8 encoder rejected the write: on the outbox the whole batch's
  settlement failed with it and its rows were re-sent each time their leases expired; on the inbox a
  failure could not be recorded. The processors' `MaxErrorMessageLength` cut and the EF store's
  `DeadLetterPendingAsync` reason now stop before the pair.

## [Unreleased] — the outbox and the inbox are opt-in durability on the bus (#188)

The bus publishes and consumes without persistence (#186); a store makes both durable. A store is
the outbox **and** the inbox of one `DbContext`, configured on the bus, and a host may have several.

### Breaking

- **Composition.** `bus.UseEntityFrameworkOutbox<TContext>(store => ...)` replaces
  `AddEfCoreOutbox<TContext>()` and `AddEfCoreIntegrationEvents<TContext>()`: one store per
  `DbContext`, and calling it again for the same context configures that store.
  `bus.UseMediatRDomainEvents()` replaces `AddMediatRDomainEvents()`.
  `OutboxInboxProcessingExtensions.AddOutboxInboxProcessing()` is removed: a store provider calls
  `AddMessageStore`, which registers the engine. `modelBuilder.ApplyMessagingConfiguration()` stays
  the only model hook.
- **One way to publish: `IMessageBus` / `IEventPublisher.PublishAsync`.** With a store the
  publication is *enlisted* in the store's `DbContext` of the current scope — added, never saved,
  and no open transaction is required: the caller's `SaveChanges` commits it with the business data.
  Removed: `IIntegrationEventPublisher`, `IIntegrationEventWriter` (`HasOpenTransaction` included),
  `IntegrationEventWriteResult`.
- **The inbox guard replaces ingestion.** Removed: `IInboxWriter`, `IInboxSettlementStore`,
  `InboxWriteResult`; added: `IInboxGuardStore`, `InboxRowState`. `IEnvelopeReceiver` stays the
  receiving seam and runs the receive pipeline; `EnvelopeReceiveResult` now carries a
  `ReceiveDisposition` (`Acknowledge`, `DeadLetter`, `Redeliver`, `PauseAndRedeliver`, `Unsettled`)
  instead of row counts. `Unsettled` is never an acknowledgement.
- **Removed: `MessageKind`, `OutboxDispatcherKeys`, `MediatROutboxDispatcher`,
  `DomainEventsCascadeNotificationPublisher`, `OutboxMessage.OriginMessageId`.**
  `OutboxMessage.MessageKind` is replaced by `OutboxMessage.Endpoint` (`null` for the transport,
  `"local"` for the local endpoint). `IOutboxDispatcher` is internal.
- **Store providers: `IOutboxProcessorStore.ClaimBatchAsync(batchSize, lockDuration, OutboxEndpoints
  excluded, ct)`** is the one claim signature, with no default implementation: a store must leave out
  the rows of the excluded endpoints — those in back-off — or a broker outage starves the local rows
  again. Filter on `OutboxMessage.Endpoint` with an index led by the status, then the endpoint (the EF
  store's `IX_OutboxMessages_Endpoint_Dispatchable`). A store must also settle the new
  `OutboxOutcomeKind.Deferred` (`OutboxOutcome.Deferred(messageId, nextAttemptAtUtc)`): `Pending` at
  that next attempt, the retry count and the error text left alone.
- **Log events.** 1004 and 1009 no longer carry `ReleasedCount` — an endpoint outage releases
  nothing any more — and 1009 carries `Endpoint` instead of `MessageKind`. Both keep their event
  names and now say why an endpoint is down; what it defers is the new 1010 (`Warning`: the
  endpoint, the count, the earliest and the latest next attempt). An alert on 1004/1009 grouping by
  `ReleasedCount` or `MessageKind` needs the new properties.
- **`MicroKit.Messaging.MediatR` no longer replaces MediatR's `INotificationPublisher`**, and no
  longer has access to `MicroKit.Messaging`'s internals: it is built on the public SPI.
- **The inbox consumer key is version-free.** An inbox row's `ConsumerType` is now
  `Namespace.Type, AssemblyName` (`MessageConsumerKey.Of(handlerType)`), for bus handlers and
  notification handlers alike; it was the handler type's `AssemblyQualifiedName`, so every
  assembly-version bump changed every key, and a message redelivered across a deployment found no row
  and ran its handler again. The transformation removes every `, Version=…`, `, Culture=…` and
  `, PublicKeyToken=…` part of the old key, those of generic type arguments included
  (`MessageConsumerKey.FromAssemblyQualifiedName`). Existing rows must be rewritten when the new
  version is deployed (see *Migration*): under its old key a `Processed` row no longer skips a
  redelivery, and a `Failed` row is dead-lettered as an unknown consumer on its next retry.
- **Store providers: `IInboxGuardStore.ExecuteAsync<TState, TResult>(state, operation,
  verifySucceeded, verifiedResult, ct)`** replaces the form without state: the two callbacks take
  the state, so the engine passes static lambdas and allocates no closure per handler.
- **A notification handler registered as a singleton is a start failure**, naming the fix: register
  it transient or scoped. It would be shared by every delivery, and resolving it builds its
  siblings too. An instance registration — a singleton — was already rejected.
- **Without a store, `UseMediatRDomainEvents()` dispatches no domain event after a handler.** There
  is no engine save after it, so an in-transaction `IDomainEventHandler` run there would stage
  writes nothing saves. The events a handler leaves pending are reported instead (2310, `Error`):
  raise them before a save that dispatches — a MediatR command with the transaction behavior — or
  configure a store.

### Added

- **Stores, as an SPI** (`MicroKit.Messaging.Spi`): `MessageStoreKey`, `IMessageStoreSet`,
  `MessageStoreBuilder` and `AddMessageStore`, the path any store provider registers its store's
  services by; `UseEntityFrameworkOutbox` is built on it alone. `EntityFrameworkOutbox.KeyOf<TContext>()`
  names an EF Core store.
- **`PublishOptions.Store`** names the store of a publication. Otherwise, first match: the store of
  the delivery the scope runs, the only store, the store bound to the message type's assembly
  (`store.ForAssemblyContaining<TMarker>()`). No rule matching is an
  `IntegrationEventConfigurationException` naming the fix — never a guess, never a direct send.
- **The inbox guard.** With a store, each handler runs under its inbox row, one row per
  (message, handler): a redelivery while the row exists in any state is skipped; a first delivery
  runs as one operation of the store's execution strategy, its row, its work, its publications and
  its cascade events committing together, the outcome of an unknown commit verified by reading the
  row; a failure rolls everything back and is recorded on the row in its own transaction before the
  delivery is acknowledged; the store's loop owns the retries.
- **The local endpoint.** A domain-event notification is a local message: never handed to a
  transport, no `[MessageContract]` needed. With a store it is an outbox row routed `"local"`,
  delivered by the store's loop to each `INotificationHandler` as a consumer of its own, under its
  own inbox row. Without a store it is queued in memory, one entry per (message, handler), each
  with its own retries and dead letter. `ILocalMessageSender`, `ILocalConsumerSource`,
  `LocalConsumer` and `MessagingIntegrationExtensions` are the SPI an integration package builds on.
- **Cascade events are delivered.** A domain event raised by a handler is dispatched after it and
  before the engine saves its work, so it commits with that work and is delivered. The known defect
  that lost it is closed.
- **One engine loop per store** (outbox, inbox retries, their retention), each with its own back-off:
  a store whose database is unreachable never delays another.
- **Start checks**, each naming its fix: a store whose `DbContext` is not registered; a model
  without the messaging entities; several stores and an unbound handler or local consumer; an
  assembly bound to two stores; `UseMediatRDomainEvents()` without MicroKit.MediatR; a notification
  handler registered as an open generic, a factory, an instance or a singleton, or for an abstract
  notification.
- **One loop guard.** Every long-running loop — each store's outbox, inbox and retention loops, the
  local queue, the in-memory transport — ends only on a host stop: an `ObjectDisposedException` while
  the host runs, a logging provider that throws, or a configuration fault (1402) is a failed cycle
  with its back-off, never the end of the loop. A root container that cannot create a scope while the host
  runs (disposed, or failing any other way) pauses the in-memory loops as a dependency outage — requeued, nothing charged — never a busy loop that
  dead-letters the queue; a handler's own disposed provider, the container healthy, stays a counted
  failure that dead-letters at the limit.
- **`MessageConsumerKey`** (`MicroKit.Messaging.Spi`): the version-free consumer key, for an
  integration package naming its own `LocalConsumer.ConsumerType`.
- **Events:** 4000 (`Error`) an enlisted row its scope never saved — lost, and never silent; 4001
  (`Debug`) an enlisted row discarded with the change tracker; 1400 a store service that cannot be
  activated; 1401 a failed loop cycle with its back-off; 1402 a configuration fault — the batch
  released, the loop backed off, never ended; 1403 the stores the engine drains; 2200–2209 the inbox guard (2209: a guard store that
  reports itself unreachable — a dependency outage, nothing charged); 2300–2305 the local endpoint
  (2305: its loop failed outside any message); 2310 domain events a handler left undispatched on a
  host with no store; 3017 the in-memory transport's loop failed outside any envelope.
- **An unreachable guard store is a dependency outage.** A store provider's `IInboxGuardStore` says
  its database cannot be reached by throwing `InboxDependencyUnavailableException` from `FindAsync`
  or `TryInsertFailedAsync`: the delivery pauses and is redelivered, nothing charged, and a local row
  is deferred. Any other fault — a value too long for its column — stays a counted failure that
  dead-letters in time. The EF store raises it when its connection cannot be opened, or when the
  provider calls the fault transient.
  1010 and the 1004/1009 changes are under *Breaking*.

### Fixed

- A host stop anywhere between scope creation and settlement releases every claimed row, outbox and
  inbox, with its attempt count unchanged (#128).
- A registered service whose constructor throws is reported as an activation failure (1400), with
  back-off, never as "not registered"; a missing registration is rejected at start (#127).
- A notification handler with a dependency that cannot be built no longer fails its siblings: each
  is activated on its own.
- A local row whose consumer's store is down — its inbox row cannot be reached — is deferred under
  the local endpoint's back-off, nothing charged, never dead-lettered; the store's transport rows
  keep their cadence.
- A publication enlisted by a guarded attempt that rolls back without saving — its handler threw —
  is reported discarded with the attempt (4001, `Debug`), not lost (4000, `Error`). A row left
  unsaved in any other open transaction — a host's own, through `UseTransaction` — is still lost
  (4000).
- The EF stores implement `IDisposable` as well as `IAsyncDisposable`, with the same logic: a scope
  disposed synchronously no longer throws, and still reports a lost row (4000).
- A broker provider's `IMessageTransport` now sends a store's transport rows: every store registers
  the transport dispatcher, which a provider had no public way to register. With no transport at
  all, a transport row is deferred (event 1009, naming the call to add) instead of stopping the
  store's loop.
- An endpoint that is down never holds back the other. When a store's transport rows cannot be sent
  (no transport, or the broker unreachable), they are deferred to the end of the transport's own
  back-off — `Outbox.PollingInterval` doubling up to `Outbox.TransportUnavailableBackoff`, cleared by
  the first row sent — with no retry counted; while it runs the claim leaves the endpoint's rows out,
  so the local rows are delivered at the normal cadence however many transport rows are waiting, and
  the waiting rows are not rewritten. The reverse holds for a local consumer's dependency outage. A
  down broker is tried once per back-off period, not once per cycle. What a store provider must do
  for it is under *Breaking*.

### Migration

Hosts own their migrations (none ships). With EF Core, `dotnet ef migrations add` after upgrading
produces the column changes; **edit it before applying it**, so the rows still pending are routed,
not dead-lettered — a pending domain-event row with no `Endpoint` is read as a transport row:

```sql
-- OutboxMessages
ALTER TABLE "OutboxMessages" ADD "Endpoint" character varying(64) NULL;
UPDATE "OutboxMessages" SET "Endpoint" = 'local' WHERE "MessageKind" = 'Notification';
ALTER TABLE "OutboxMessages" DROP COLUMN "MessageKind";
DROP INDEX "UX_OutboxMessages_Origin_ContractName";
ALTER TABLE "OutboxMessages" DROP COLUMN "OriginMessageId";
ALTER TABLE "OutboxMessages" ADD "Headers" text NULL;      -- the publication's own headers, JSON
CREATE INDEX "IX_OutboxMessages_Endpoint_Dispatchable"   -- the claim that leaves a down endpoint out
    ON "OutboxMessages" ("Status", "Endpoint", "CreatedAtUtc");

-- InboxMessages
ALTER TABLE "InboxMessages" ADD "Source" text NULL;        -- what a retry rebuilds its context from
ALTER TABLE "InboxMessages" ADD "Headers" text NULL;
```

The version-free consumer key. A message redelivered across an earlier version bump has a row per
version for one handler, which the rewrite would collapse onto one key and the unique index refuse:
the `DELETE` keeps one per message and handler first — a `Processed` row if there is one, else the
newest — then the `UPDATE` rewrites the rest:

```sql
-- InboxMessages.ConsumerType: the version-free consumer key
DELETE FROM "InboxMessages" AS m
 USING (SELECT "RowId",
               row_number() OVER (
                   PARTITION BY "MessageId",
                                regexp_replace("ConsumerType", ', (Version|Culture|PublicKeyToken)=[^,\]]+', '', 'g')
                   ORDER BY ("Status" = 'Processed') DESC, "ReceivedAtUtc" DESC) AS n
          FROM "InboxMessages") AS d
 WHERE m."RowId" = d."RowId" AND d.n > 1;
UPDATE "InboxMessages"
   SET "ConsumerType" = regexp_replace("ConsumerType", ', (Version|Culture|PublicKeyToken)=[^,\]]+', '', 'g')
 WHERE "ConsumerType" ~ ', (Version|Culture|PublicKeyToken)=';
```

The statements are PostgreSQL's; the names are the mapped table, column and index names. The two
consumer-key statements give exactly the keys the code builds, and are run from this file by
`ConsumerKeyMigrationTests`.

**Upgrade procedure: stop every instance, run the migration, start the new version.** A rolling
deployment is not supported for this upgrade: the other schema changes already require it — `MessageKind`
is dropped while an old instance still reads and writes it, and the new columns are read by the new
version from its first batch. The consumer-key change adds nothing new to that procedure: once every
instance is stopped, no old instance writes a versioned key after the `UPDATE`, and no new instance
looks a row up under its new key before it. The order of the first three statements matters: set `Endpoint` before `MessageKind` is dropped. In code: replace each
`IIntegrationEventPublisher.PublishAsync` with `IMessageBus.PublishAsync` — and drop the transaction
it required: the caller's `SaveChanges` is enough — `AddEfCoreOutbox<TContext>()` with
`bus.UseEntityFrameworkOutbox<TContext>()`, and `AddMediatRDomainEvents()` with
`bus.UseMediatRDomainEvents()`.

## [Unreleased] — one configuration entry point, handler discovery and validated options (#187)

### Breaking

- **One entry point: `services.AddMicroKitMessaging(bus => { ... })`**, returning the builder for
  chaining. Removed outright: the `AddMicroKitMessaging(Action<OutboxProcessorOptions>?,
  Action<InboxProcessorOptions>?)` overload, `AddIntegrationEventContracts`,
  `AddIntegrationEventSubscriptions`, `AddIntegrationEventPublishing`,
  `AddIntegrationEventConsumption`, `MessagingBuilder.AddMessageHandler<THandler, TEvent>()`,
  `IntegrationEventContractBuilder`, `IntegrationEventSubscriptionBuilder` and
  `IntegrationEventServiceCollectionExtensions`. `MessagingBuilder.AddTransportDispatcher()` is
  internal: `UseInMemoryTransport()` registers it.
- **The source of a publication is the service name.** The per-module `source` argument is gone:
  `bus.ServiceName` names the service, its endpoint and the `Source` of everything it publishes.
  Precedence, lowest first: `IHostEnvironment.ApplicationName`, `MicroKit:Messaging:ServiceName`,
  `bus.Configure(...)`, `bus.ServiceName`. Missing everywhere, the host fails to start.
  `bus.ServiceName = ""` or whitespace throws `ArgumentException`.
- **A handler is its subscription.** `Consumes<T>()` is gone: `bus.AddHandler<THandler>()`
  registers one subscription per closed `IMessageHandler<T>` the handler implements, and the type's
  `[MessageContract]` binds the wire name.
- **Options are `IOptions<MessagingOptions>`** — `ServiceName`, `Outbox`, `Inbox` — bound from
  `MicroKit:Messaging`, validated at start, configured in code with `bus.Configure(...)`.
  `OutboxProcessorOptions` and `InboxProcessorOptions` keep their properties and are resolved as
  forwards of `MessagingOptions.Outbox` and `.Inbox`. Values that were accepted silently now fail at
  start: a size below 1, an interval of zero or less, `PollingInterval` above `MaxPollingInterval`,
  a delay above 4294967294 ms, an `OutcomeFlushTimeout` above `int.MaxValue` ms.
- **The composition is validated at host start**, by a hosted service `AddMicroKitMessaging`
  registers before anything else, replacing the registry validator. One
  `IntegrationEventConfigurationException` lists every problem: a published or handled type without
  (or with an unreadable) `[MessageContract]`, two types claiming one wire type, two
  `AddMicroKitMessaging` calls with different service names, a publication with no transport, and an
  outbox or inbox store registered without `AddOutboxInboxProcessing()`. `[MessageContract]` on a
  published type is no longer checked inside `Publishes<T>()`; it is reported at start with the rest.
- **`InMemoryBroker` is publish/subscribe by endpoint.** A host binds its `ServiceName` endpoint to
  the contracts its handlers handle; a send copies the envelope to every endpoint bound to its type.
  Hosts sharing a `ServiceName` compete for one endpoint. A type no endpoint is bound to reaches no
  one and is logged at `Warning` (event 3014). `GetFailedAttempts(endpoint, messageId)` and
  `GetDeadLetters(endpoint)` replace `GetFailedAttempts(messageId)` and `DeadLetters`.
  InMemoryBroker binds a host's endpoint on first transport use or at host start, whichever comes
  first; across hosts sharing one broker, start consumers before producers.
- **`IIntegrationEventPublisher` is registered by `AddEfCoreIntegrationEvents<TContext>()`**, next
  to the writer it requires. `IEnvelopeReceiver` is registered by `AddMicroKitMessaging`.

### Added

- `bus.Publishes<T>()`, `bus.AddHandler<THandler>()`,
  `bus.AddHandlersFromAssemblyContaining<T>()` (`[RequiresUnreferencedCode]`: it scans by
  reflection), `bus.ServiceName`, `bus.Configure(Action<MessagingOptions>)`, `MessagingOptions`.
- Calling `AddMicroKitMessaging` more than once adds to one composition, so each module of a
  monolith may make its own call.

### Fixed

- A handler implementing `IMessageHandler<T>` for two types is invoked through the right method on
  the inbox path. The handler registry was keyed on the consumer alone, so the second type's
  registration replaced the first and the inbox dead-lettered the other type's rows.
- The receive paths read a message's contract name and version from the registry, which read the
  attribute once at registration, instead of reflecting on every delivery.
- A host that registers its own outbox or inbox store without `AddOutboxInboxProcessing()` fails at
  start instead of staging rows nothing drains.

### Migration

```csharp
// Before
services.AddIntegrationEventContracts("/shop/orders", e => e.Publishes<OrderPlaced>());
services.AddIntegrationEventSubscriptions(e => e.Consumes<InvoiceSettled>());
services.AddMicroKitMessaging(o => o.BatchSize = 200)
    .AddEfCoreOutbox<AppDbContext>()
    .AddTransportDispatcher()
    .AddIntegrationEventPublishing()
    .AddIntegrationEventConsumption()
    .AddEfCoreIntegrationEvents<AppDbContext>()
    .AddMessageHandler<InvoiceSettledHandler, InvoiceSettled>();

// After
services.AddMicroKitMessaging(bus =>
{
    bus.ServiceName = "/shop/orders";
    bus.Publishes<OrderPlaced>();
    bus.AddHandler<InvoiceSettledHandler>();
    bus.Configure(o => o.Outbox.BatchSize = 200);
    bus.AddEfCoreOutbox<AppDbContext>();
    bus.AddEfCoreIntegrationEvents<AppDbContext>();
    bus.UseInMemoryTransport();   // or a broker provider's transport
});
```

A test reading `InMemoryBroker.DeadLetters` or `GetFailedAttempts(id)` passes the endpoint — the
host's service name — first.

## [Unreleased] — the bus publishes and consumes without persistence (#186)

### Added — a message bus that needs no database

- **`IMessageBus` and `IEventPublisher`**, scoped. `PublishAsync<T>(message, PublishOptions?, ct)`
  goes straight to the transport and returns the `MessageId`. Tenant, correlation and causation
  are read from the scope's `IExecutionContext` — never from an `AsyncLocal` — so a message
  published while handling another inherits its tenant and correlation and takes the incoming
  message id as causation. `PublishOptions.TenantId` supplies a tenant outside a message; one that
  contradicts a non-null ambient tenant throws `IntegrationEventPublishException` before anything
  is sent. With no transport registered, `PublishAsync` throws
  `IntegrationEventConfigurationException`.
- **A receive pipeline**, inline: transport → message scope → execution context filled from the
  envelope → `IMessageScopeInitializer`s in registration order → `IMessageReceiveMiddleware`s →
  handler. Each handler of a contract runs in its own scope. Three verdicts: permanent
  (dead-letter at once: undeserializable body, unknown contract, bad id,
  `PermanentMessageException`), transient (redeliver: any other exception), dependency unavailable
  (`InboxDependencyUnavailableException`: pause the endpoint, redeliver without counting). Several
  handlers yield the most redeliverable verdict. Host shutdown is not a failure: an
  `OperationCanceledException` under a cancelled host token, or an `ObjectDisposedException`,
  leaves the message unsettled with its attempt count unchanged (#128 folded in).
  **Delivery is at-least-once, and without an inbox a handler that already succeeded runs again
  when another handler of the same message fails.** #188 removes the rerun.
- **`IMessageSendMiddleware`** and **`IMessageReceiveMiddleware`**, registered with
  `AddSendMiddleware<T>()` / `AddReceiveMiddleware<T>()`, run in registration order. The reserved
  headers are written after the last send middleware and overwrite whatever it set: a middleware
  cannot forge the tenant. A send middleware that does not call the rest of the pipeline makes
  `PublishAsync` throw rather than succeed silently.
- **`IMessageScopeInitializer`** (`AddScopeInitializer<T>()`): runs after the message scope is
  created and its context filled, before the handler or any of its dependencies is resolved, so an
  adapter can establish a tenant before a `DbContext` is configured (#189, #190).
- **`PermanentMessageException`**, in the application namespace: a handler's permanent verdict on
  the bus and on the inbox path alike, without referencing `MicroKit.Messaging.Spi`.
- **The in-memory transport**, `UseInMemoryTransport(InMemoryBroker? broker = null)`: the only
  transport of this release and the only feature here that registers a hosted service (its consume
  loop). A host may supply the `InMemoryBroker` so successive hosts share one queue. The broker
  bounds redelivery (`MaxDeliveryAttempts`, default 5), pauses on an unavailable dependency
  (`DependencyUnavailableBackoff`), and exposes `DeadLetters` and `GetFailedAttempts(id)`.
- **`ConfigureJson(Action<JsonSerializerOptions>)`** on the builder, backed by `IOptions`: host
  converters and a `JsonSerializerContext` in `TypeInfoResolverChain`, used to serialize and to
  deserialize. Reflection stays the fallback after the host's resolvers.
- **`MessageHeaders`** (SPI): `tenantid`, `correlationid`, `causationid`, `traceparent`,
  reserved case-insensitively.
  `traceparent` is set from `Activity.Current` on publish when one exists.
- **`OutboxInboxProcessingExtensions.AddOutboxInboxProcessing()`** (SPI): the seam a store
  provider calls to register the outbox and inbox workers, processors, coordinators and metrics.
  Transitional until #188.

### Changed — BREAKING

- **`IMessageHandler<T>.HandleAsync(T message, MessageContext context, CancellationToken ct)`.**
  `MessageContext` carries `MessageId`, `ContractName`, `ContractVersion`, `Source`,
  `OccurredOnUtc`, `TenantId`, `CorrelationId`, `CausationId` and `Headers`. On the transitional
  inbox path it is built from the row, which records no source and no headers: those are empty.
  Migration: add the `MessageContext context` parameter to every handler.
- **`[MessageContract(name, Version = n)]` replaces `IntegrationEventAttribute`**, with no alias.
  The wire type is `<name>.v<n>`, `Version` defaults to 1, and a name already ending in
  `.v<digits>` is rejected. The registry and the outbox `ContractName` use the wire type, so a
  contract keeps its wire name when migrated as
  `[IntegrationEvent("orders.placed.v1")]` → `[MessageContract("orders.placed")]`.
- **`MessageEnvelope` is a sealed class with init-only members aligned on CloudEvents**: `Id`,
  `Source`, `Type`, `Time`, `DataContentType`, `DataSchema`, `Headers`, and a
  `ReadOnlyMemory<byte> Body`. The positional record is gone, and with it `MessageId`,
  `ContractName`, `Payload`, `TenantId`, `CorrelationId`, `CausationId` and `OccurredOnUtc` as
  members: tenant, correlation and causation travel as headers. The outbox and inbox rows keep
  their string `Payload`; `TransportOutboxDispatcher` and `EnvelopeReceiver` convert it as UTF-8
  `application/json` at the boundary, and `EnvelopeReceiver` rejects any other content type or a
  non-GUID id as permanent.
- **`IMessageSerializer` works on bytes and types**: `ContentType`,
  `Serialize(object, Type) → ReadOnlyMemory<byte>`, `Deserialize(ReadOnlyMemory<byte>, Type)`.
  The lookup from a name to a type belongs to the registry; the outbox and inbox paths resolve
  their rows' `EventType` themselves. The default throws `JsonException` on a malformed body
  instead of returning null. The outbox path refuses a serializer whose content type is not
  `application/json` with `OutboxConfigurationException`, rather than decoding its bytes as text.
  Supersedes #174.
- **`AddMicroKitMessaging()` registers no hosted service.** `OutboxWorker`,
  `OutboxRetentionWorker`, `InboxWorker` and `InboxRetentionWorker` — and the processors and
  coordinators they drive — are registered by `AddEfCoreOutbox<TContext>()`, through
  `AddOutboxInboxProcessing()`. A host composing the outbox through `AddEfCoreOutbox` is
  unaffected; a host that relied on `AddMicroKitMessaging()` alone for the workers — with stores it
  registered itself — must now call `AddOutboxInboxProcessing()` on the builder, or no worker runs. The signature of `AddMicroKitMessaging()` is unchanged (#187 replaces it).
- The architecture rule that no MicroKit package ships an `IMessageTransport` now admits exactly
  one: Core's internal in-memory transport, registered with its consume loop.
- Core now references `Microsoft.Extensions.Options`, which backs `ConfigureJson`.

## [Unreleased] — the user API is separated from the storage and transport SPI

### Changed — BREAKING: `MicroKit.Messaging.Abstractions` splits into an API and an SPI (#185)

`MicroKit.Messaging.Abstractions` published 54 types in one flat namespace, mixing the application
surface with the engine's internals. An application developer met the coordinators, the processors,
nine store contracts, the mutable EF rows and the batch plumbing instead of the eight types it
uses, and every internal change was a public break. The package now has two layers, and **no
behaviour changes**.

**Namespace `MicroKit.Messaging` — the application surface, eight types.** `IIntegrationEvent`,
`IntegrationEventAttribute`, `IIntegrationEventPublisher`, `IMessageHandler<T>`, `MessageId`,
`IntegrationEventPublishException`, `IntegrationEventConfigurationException`,
`InboxDependencyUnavailableException`.

`InboxDependencyUnavailableException` is in the application surface rather than the SPI because
**application code is its only source**: nothing in the module throws it, an `IMessageHandler<T>`
raises it to abandon a batch whose shared dependency is down, and the engine catches it. That is
the opposite direction from every exception in `MicroKit.Messaging.Spi`. `IMessageHandler<T>`
now documents the full throw-side contract with `<exception>` tags.

**Namespace `MicroKit.Messaging.Spi` — the contract for store, transport and dispatcher authors,
38 types, same package.** `IMessageTransport`, `MessageEnvelope`, `IEnvelopeReceiver`,
`EnvelopeReceiveResult`, `IMessageSerializer`, `IOutboxDispatcher`, `OutboxDispatcherKeys`, the
nine outbox/inbox store interfaces, `IIntegrationEventWriter`, `IntegrationEventWriteResult`,
`OutboxMessage`, `InboxMessage`, the claim/outcome/key types, `CorrelationId`, `CausationId`, the
six row and outcome enums, and the five exceptions that cross the seam.

Migration is a `using`: add `using MicroKit.Messaging.Spi;` (or a `global using`) wherever a store,
transport or row type is named. Note that namespace nesting is one-way — `MicroKit.Messaging.Spi`
sees `MicroKit.Messaging`, not the reverse.

### Changed — BREAKING: the engine seams and the registries are internal (#185)

**The four drain seams and their batch types left the package entirely** and are now `internal` to
`MicroKit.Messaging`, in `MicroKit.Messaging.Processing`: `IOutboxCoordinator`, `IInboxCoordinator`,
`IOutboxProcessor`, `IInboxProcessor`, `OutboxBatchResult`, `InboxBatchResult`,
`OutboxBatchAbortReason`, `InboxBatchAbortReason`.

This supersedes ADR-MSG-002's *Public surface (v1)*, which kept them public so a deferred
`MicroKit.Messaging.Multitenancy` package could supply a per-tenant coordinator. That served the
database-per-tenant topology, which tenant fairness (#124) does not cover; the requirement is now
tracked by **#191** as a generic multi-store engine *inside* Core, so no external package needs
these seams. `internal` → `public` stays additive if that changes.

**Also now `internal`, in the `MicroKit.Messaging` assembly** — their namespaces are unchanged:
`InboxMetrics` (`MicroKit.Messaging.Processing`), `MessageHandlerRegistry`
(`MicroKit.Messaging.Registry`), and `IntegrationEventRegistry`, `IntegrationEventRegistration`,
`IntegrationEventSubscription`, `IntegrationEventContracts`, `IntegrationEventSubscriptions`
(`MicroKit.Messaging.Publishing`). None appeared in a public signature.
`IntegrationEventContractBuilder` and `IntegrationEventSubscriptionBuilder` stay public — they are
the fluent configuration API.

### Added: `MessagingDiagnostics` (#185)

```csharp
public static class MessagingDiagnostics            // namespace MicroKit.Messaging
{
    public const string InboxMeterName = "MicroKit.Messaging.Inbox";
}
```

`InboxMetrics.MeterName` was the documented way to subscribe to the inbox counters, and
`InboxMetrics` is now internal. **Migration: `AddMeter(InboxMetrics.MeterName)` becomes
`AddMeter(MessagingDiagnostics.InboxMeterName)`.** The meter name itself is unchanged, so no
collector configuration moves. The type is named for diagnostics rather than metrics because it
will also carry the `ActivitySource` name when tracing lands (#186, #126).

### Added: the public surface is pinned (#185)

`PublicSurfaceTests` pins the complete visible surface of all four shipped assemblies, grouped by
namespace, so widening it again costs a deliberate edit. It asserts set equality in both
directions — an unexpected type fails, and a stale allow-list entry fails too — and covers every
namespace, not only `MicroKit.Messaging` and `MicroKit.Messaging.Spi`: `MicroKit.Messaging.Processing`
and `MicroKit.Messaging.Registry` must expose nothing at all, which is the property most easily lost
by accident.

## [Earlier unreleased work] — outbox and inbox claim rewrites

Both sides of the module move off the per-message lease and onto an atomic batch claim carrying an
ownership token. Round trips per batch drop from `2N+1` to two or three plus one settlement — flat
in `N` — on the outbox, and to three on the inbox.

**The inbox is deliberately not a mirror of the outbox**, and that is the whole of its design. An
outbox may batch its settlement: widening the crash window there widens only duplication, and the
inbox absorbs it downstream. For the inbox there is no downstream — the inbox *is* the absorber, so
a crash between a handler returning and its row being marked reruns the handler with its business
side effects. Inbox **success** therefore settles inside the handler's own transaction; only
failures and releases are batched.

See ADR-MSG-015 (outbox) and ADR-MSG-017 (inbox).

### Changed — BREAKING: `OutboxMessageFactory` is internal

**`OutboxMessageFactory` becomes `internal sealed`**, leaving the `MicroKit.Messaging` public
surface. It is an internal collaborator: the container builds it — `AddMicroKitMessaging()`
registers it as a singleton — and its only consumers, `IntegrationEventPublisher` and, through
`InternalsVisibleTo`, `OutboxDomainEventSink`, receive it by constructor injection. No consumer is
meant to build outbox rows through it. ADR-MSG-002's v1 discipline makes Core's concrete
implementations `internal sealed`, and this type was an exception to it — **not the last one**:
`InboxMetrics` and `MessageHandlerRegistry` are still `public`. Both are owed before `2.0.0` under
ADR-GLOBAL-002 D10, and neither changes in this release.

The packages are `1.0.0-preview.*` with no external consumers, so the break ships outright rather
than accumulating a permanent shim, and no `[Obsolete]` member is available before `2.0.0`
(ADR-MSG-016 §4, ADR-GLOBAL-002 D10). The precedent is `IMessagePublisher`: named in the
`1.0.0-preview.4` inventory and removed with no shim (*Changed — BREAKING (in-process transport
withdrawn)*, below). Discharges ADR-GLOBAL-002 migration step 6, a precondition of the first tag.

**Migration — the type is no longer reachable, so there is no call to rename.** Nothing outside
`MicroKit.Messaging` can name `OutboxMessageFactory`. A consumer on `1.0.0-preview.4` meets this one
break and no other: the `Create` → `CreateNotification` rename recorded under *Changed — integration
events are outbox rows; the dedicated table is retired*, below, never reached a released package.
Publish integration events through `IIntegrationEventPublisher.PublishAsync` inside your own
transaction, and domain events through `AddMediatRDomainEvents()`: both stage the row for you, with
metadata assigned from the ambient `IExecutionContext`.

### Added — the receiving seam: the inbox has a producer again

`IEnvelopeReceiver` turns one `MessageEnvelope` arriving from a transport into one `InboxMessage`
per registered consumer. It is the mirror of `IMessageTransport` and runs in the opposite
direction: a provider *implements* the transport and MicroKit calls it, while MicroKit *implements*
the receiver and a provider's consume loop calls it. So unlike the transport, an implementation
does ship — `EnvelopeReceiver`, in `MicroKit.Messaging`.

**Returning from `ReceiveAsync` means the message is durably recorded and the broker may be
acknowledged.** That is the contract, and it carries the same conformance obligation `SendAsync`
does. A provider that acknowledges before the returned `ValueTask` completes turns every row it has
not yet written into a message that exists nowhere: the broker considers it delivered, this process
never recorded it, and nothing logs the loss.

The fan-out is **contract name → local type → consumers**. `IntegrationEventRegistry` resolves the
wire name to *this* process's own CLR type — never the producer's, whose assembly a consumer does
not hold — and `MessageHandlerRegistry.GetHandlers` resolves that type to its handlers. Both seams
were kept alive with no caller through the last step for exactly this.

`EnvelopeReceiveResult` reports the per-consumer tally: `RowsAdded`, `Duplicates`,
`ConsumersMatched`. A redelivery is reported, never thrown, and **the consumers after a duplicated
one still get their rows** — an early exit there would turn a partial redelivery into permanent
loss for consumers 3..N.

**Registration.** `AddIntegrationEventPublishing()` and `AddIntegrationEventConsumption()` both
register the receiver; either is enough, in any order. There is no builder method of its own —
nothing to configure, and a method whose omission is invisible until a provider fails to resolve
the seam would be worse than none.

**Two failure verdicts a provider must distinguish.** A contract name bound to no local type raises
`InboxPayloadException`: permanent, because the binding cannot appear without a redeploy, and with
no row written there is nothing to dead-letter but the broker message — **dead-letter it, never
nack it for retry**. Anything else is a real failure of the recording; the message is not recorded,
so nack it. A resolvable name with **no registered handler** writes nothing, returns
`ConsumersMatched == 0`, logs at `Warning` and increments
`microkit.inbox.envelopes.unconsumed` — correct behaviour, but never a silent one.

> ⚠ **`EventType` on an inbox row names the *receiving* process's type**, resolved from the contract
> name. `MessageEnvelope` deliberately carries no assembly-qualified name: shipping one would invite
> a receiver to call `Type.GetType` on it, which works inside a monolith and fails the day the
> producing module is extracted.

**Correlation is copied when the producer had one and minted once here when it did not.** The seam
is the last point at which a single id still covers the whole fan-out: downstream,
`OutboxMessageFactory.ResolveCorrelation` substitutes a fresh id per staging call, so N consumers of
one uncorrelated delivery would each start an unrelated chain and none of them would reach back to
the delivery that caused all of them. Causation is unchanged — copied onto the row, derived one hop
forward for the scope.

**A writer that is registered and fails to activate is not a configuration fault.**
`InboxConfigurationException` now means *unregistered*, and nothing else: the resolution is a
`GetService` null test rather than a `catch` around `GetRequiredService`. The two are not
interchangeable, because `IInboxWriter` resolves through a factory that activates the consumer's
`DbContext` — so a catch spans that whole graph while reading as a registration lookup. Under a
tenant-aware `IExecutionScopeFactory` an envelope naming an unknown tenant fails the connection
resolution with exactly that exception, and classifying it here would report a present registration
as missing and stop the consume loop for every tenant over one message's data. It now propagates
unchanged, so a provider nacks one message.

### Added — `InboxMessage.OccurredOnUtc`

The producer's business clock now survives the seam. `EnvelopeReceiver` carries
`MessageEnvelope.OccurredOnUtc` onto the row verbatim, beside `ReceivedAtUtc`.

Both clocks are needed because they answer different questions, and only one of them was recorded.
Since ADR-MSG-018 made `IIntegrationEvent` a bare marker, a payload is under no obligation to carry
a timestamp of its own — so dropping the envelope's left the business time nowhere on the receiving
side, and a handler reading `ReceivedAtUtc` was reading the relay's clock for a business fact.
`MessageEnvelope.OccurredOnUtc`'s own documentation describes it as consumer-facing (*"a consumer
ordering or windowing on this reads the business timeline rather than the relay's clock"*), which
the only shipped receiver made impossible. Structurally the same defect step 5 fixed on
`CausationId`: an envelope member documented as consumer-facing that never reached the consumer.

It lands now because no broker provider ships. Later it is a schema migration on every deployed
consumer.

> ⚠ **`ReceivedAtUtc` remains the claim's ordering key, and `OccurredOnUtc` must never become one.**
> It is caller-supplied at the far end of a wire — an optional parameter of a public publish method
> — so ordering on it lets a backdated event jump the whole queue and keep jumping it. That is the
> defect the outbox claim left behind when it moved its sort key to `CreatedAtUtc`. The column
> enters no index, no claim and no ordering; pinned by
> `ClaimBatchAsync_OrdersOnReceivedAtUtc_NotOnOccurredOnUtc` (the two clocks seeded in **opposite**
> directions, or an implementation ordering on either passes) and by
> `NoIndexTouchesOccurredOnUtc_AndTheClaimIndexSortsOnReceivedAtUtc`.

**`Source` is deliberately not added.** It is diagnostic and routing metadata with no business
semantics, it already appears in the receiver's log line and in the unbound-contract exception, and
a column nothing reads is a migration everyone pays for. Recorded so the omission reads as decided
rather than overlooked.

**Migration** (PostgreSQL / SQLite):

```sql
-- Backfill from the receipt clock: for rows that predate the column there is no better answer,
-- and it is the value a handler would previously have read anyway.
ALTER TABLE "InboxMessages" ADD COLUMN "OccurredOnUtc" timestamptz NULL;
UPDATE "InboxMessages" SET "OccurredOnUtc" = "ReceivedAtUtc" WHERE "OccurredOnUtc" IS NULL;
ALTER TABLE "InboxMessages" ALTER COLUMN "OccurredOnUtc" SET NOT NULL;

-- No index. See the warning above — indexing this column is the first step toward ordering on it.
```

> Identifiers are quoted PascalCase, matching what the shipped EF configuration emits. The earlier
> *Migration — inbox schema* block below is snake_case; that divergence is pre-existing and tracked
> as `L0-FINDINGS.md` #24.

### Fixed — a doubled `AddMessageHandler<,>()` no longer reads as a broker fault

`MessageHandlerRegistry` deduplicates on `ConsumerType`, so registering the same handler twice
contributes one consumer rather than two. It is an ordinary mistake in a composition root assembled
from several module registrations, and it was silent: `EnvelopeReceiver` fanned one envelope out to
the same consumer twice, the second write hit the dedup index, and a **first** delivery reported
`Duplicates = 1` while incrementing `microkit.inbox.messages.deduplicated` — the counter whose
documented use is spotting a lease set too short or a broker replaying. A composition typo read as a
broker fault, at a steady rate, indefinitely. A re-registration replaces rather than being ignored,
so `GetHandlers` and `TryGetInvoker` cannot return different invokers for one consumer type.

`EnvelopeReceiver` and `InboxMetrics.Record` also now agree about an unrecognised
`InboxWriteResult`: both refuse it instead of one counting it as a row added and the other counting
nothing. They carry the same two cases and a third value is this module changing an enum and missing
a call site.

### Fixed — one tenant's bad connection no longer stops the drain worker for every tenant

⚠ **Behavioural, on the drain path.** `InboxProcessor` resolved the message handler and
`IInboxSettlementStore` with `GetRequiredService` inside a `catch (InvalidOperationException)` that
raised `InboxConfigurationException`. `IInboxSettlementStore` resolves through a lambda that
activates `EfInboxStore<TContext>` and, with it, the consumer's `DbContext` — so the catch spanned
that entire graph while reading as a registration lookup. Under a tenant-aware
`IExecutionScopeFactory`, an envelope naming an unknown or de-provisioned tenant fails the
per-tenant connection resolution with exactly that exception, and because
`InboxConfigurationException` abandons the batch and **stops the worker**, one message's data fault
halted the inbox for every tenant while reporting a registration that is present as missing.

Both sites are now a `GetService` call and a null test, which separates the two cases structurally
rather than by inspecting an exception:

- **Genuinely absent registration** — `GetService` returns `null`, and it is still an
  `InboxConfigurationException`: the batch settles with every row released untouched, no retry is
  consumed, and the worker stops. A missing registration will not fix itself without a redeployment.
- **Registered but unactivatable** — the activation's own exception propagates unchanged into the
  per-message transient path. One row, one retry with jittered back-off; the rest of the batch runs.

So a handler whose constructor dependencies fail is now retried rather than treated as a
composition defect. `InboxConfigurationException`'s own remarks now enumerate both of its origins —
this drain path and `IEnvelopeReceiver`'s ingestion path, where there is no batch, no lease and no
row, so the settle-then-rethrow remediation does not apply.

`OutboxProcessor.ResolveDispatcher` and `OutboxProcessor.StampOrigin` now make the same separation —
see the next entry, which also records why the outbox's remedy for an activation failure differs.

### Fixed — a dispatcher that cannot be activated no longer stops the outbox worker

⚠ **Behavioural, on the dispatch path. No signature moves.** `OutboxProcessor` resolved
`IOutboxDispatcher` with `GetRequiredService` inside a `catch (InvalidOperationException)` that
raised `OutboxConfigurationException`. The catch spanned the dispatcher's whole activation graph, so
a dispatcher that **is** registered but whose activation threw that type — a
`TransportOutboxDispatcher` with no `IMessageTransport`, for which the container throws it, or
anything else in the graph throwing it — was reported as a missing registration, told "retrying will
not help", and stopped the worker.

Resolution is now `GetService` and a null test, and the container's verdict decides:

- **Not registered** (`GetService` returns `null`) — unchanged: `OutboxConfigurationException`, the
  batch is released with no retry consumed, and the worker stops.
- **Registered, and activation throws `InvalidOperationException`** — the message that met it and
  every one after it are released untouched, **no retry budget is consumed and nothing is
  rethrown**, and the result reports the new `OutboxBatchAbortReason.DispatcherActivationFailed`.
  The worker keeps running, backs off on the outage curve (`TransportUnavailableBackoff`) and retries
  next cycle, logging event **1009** at `Error` each time, naming the row it failed on (`MessageId`,
  `TenantId`, `MessageKind`). It is batch-wide rather than per message because, for a cause every
  message shares — a missing transport — a per-message verdict would spend every queued message's
  retry budget on one cause and dead-letter the queue. Not every cause is shared: see *Known defect*
  below.
- **Registered, and activation throws any other type** — unchanged: it reaches the batch loop as if
  the dispatcher had thrown it. `OutboxTransportUnavailableException`, `OutboxConfigurationException`
  and `OutboxPayloadException` keep their own verdicts, and anything else is retried per message.
  Only `InvalidOperationException` moved, because it is the one type the old `catch` read as a
  missing registration.
- **Anything thrown once the dispatcher exists** — unchanged, classified per message.

For a missing transport this changes what an operator sees, not what is kept: the rows still stay
`Pending` and nothing is lost, but the worker no longer stops, and a build that registers a
transport drains them on its first cycle. A cancellation or a disposed provider during that
resolution is shutdown and is not reported as 1009.

⚠ **Unintended behavioural change — an `ObjectDisposedException` during dispatcher resolution now
costs the message one retry instead of stopping the worker, cancelled token or not.** Nobody decided
this. It is a side effect of how shutdown was excluded from the activation verdict: the resolver tags
`InvalidOperationException` and excludes `ObjectDisposedException`, which derives from it, whether or
not a shutdown is under way — and an `ObjectDisposedException` is not an `OperationCanceledException`,
so it never reaches the loop's cancellation arm, not even during a shutdown.

- **Before this change:** `ObjectDisposedException` derives from `InvalidOperationException`, so the
  old `catch` caught it. The batch was released, `OutboxConfigurationException` was rethrown, and the
  worker stopped.
- **Now:** it matches no batch-fatal arm and is classified per message as transient. Each message it
  hits consumes one retry and is logged as an ordinary dispatch failure, not as 1009. The retry is
  settled on the outcome-flush timeout, not on the shutdown token, so it persists even when the host
  is stopping — provided the settlement write succeeds; if it does not, event 1008 is logged and the
  lease expires instead.
- **How a consumer meets it:** a message that meets it again and again dead-letters at `MaxRetries`,
  and one already at `MaxRetries - 1` dead-letters the first time.
  Outside a shutdown, that is a factory handing out an object that was already disposed. During
  one, it is a service that restarts often: a healthy message caught in dispatcher resolution at
  each stop loses one retry every time, with nothing wrong with the message. Dead-lettered rows come
  back only through `IOutboxAdminStore.RequeueAsync`.

Both halves are owed as their own lots, in ADR-MSG-019, *Owed, carried forward*: *The tagging filter
outside a shutdown* decides whether a non-shutdown occurrence should release the batch like any
other activation failure, and *The shutdown retry charge* decides whether a shutdown should release
rather than retry.

`OutboxBatchAbortReason.DispatcherActivationFailed` is an **additive** member of a public enum: a
consumer switching exhaustively over `OutboxBatchAbortReason` now sees a value it does not handle.

**Known defect — one tenant can stall the outbox for every tenant.** The dispatcher is activated in
the scope of the row being dispatched, built from its `TenantId`, so a tenant-aware composition can
throw `InvalidOperationException` during activation for one tenant only. (The same failure thrown
as any other untyped exception is retried per message and dead-letters at `MaxRetries`; no other
tenant waits.)
A cause that never clears — a de-provisioned tenant — leaves
that row oldest: it heads every claim, every batch aborts before anything publishes, and nothing
moves for any tenant, with no retry budget spent and therefore no dead-letter exit. Nothing is lost,
event 1009 names the blocking row, and the way out is a SQL statement given in the README under
*Sending to a broker*. The fix is owed. See ADR-MSG-019.

### Removed — `InboxIngestionValidator`, and the `AddMessageHandler<,>()` boot failure with it

`AddMessageHandler<THandler, TEvent>()` no longer fails at startup. The validator existed only to
convert "handlers registered, nothing produces inbox rows" into a loud boot failure rather than a
queue that looks idle; the receiving seam removes the condition, so the check goes with it, exactly
as ADR-MSG-019 said it would. **Removing the validator does not remove the safety net:** a
genuinely missing registration still raises `InboxConfigurationException` and still stops the
worker — see the drain-path entry above for how that case is now told apart from a registration
that is present but cannot be activated.


### Changed — integration events are outbox rows; the dedicated table is retired

`IIntegrationEventPublisher.PublishAsync` now writes a `MessageKind.Contract` row into
`OutboxMessages`, inside the caller's transaction. The chain is closed: a notification handler
publishes, `TransportOutboxDispatcher` builds a `MessageEnvelope`, and the message leaves the
process on the queue's second pass.

The separate-table argument was aimed at a discriminator *inferred* from the payload's CLR type,
where one misregistration could feed integration events into the MediatR fan-out. `MessageKind` is
not that: the nature of a row is declared by whoever wrote it and read back from a column, both
dispatchers switch on it, and it is visible to SQL. Two models for one notion had no remaining
justification.

**Removed.** `IntegrationEventMessage`, `IntegrationEventStatus`,
`IntegrationEventMessageConfiguration`, and the `IntegrationEventMessages` table with its three
indexes. Re-introduction is blocked by `NoAssemblyStillCarriesTheDedicatedIntegrationEventTable`.

**`IIntegrationEventWriter.AddAsync` takes an `OutboxMessage`, returns `IntegrationEventWriteResult`,
and writes rather than merely tracking — and the interface gains `HasOpenTransaction`.** The replay key on `(OriginMessageId, ContractName)` can
only be consulted by attempting the insert, and the answer has to reach `PublishAsync` before it
returns — otherwise the violation surfaces out of the caller's own `CommitAsync`, where nothing can
absorb it and every notification handler would need a `try`/`catch` on a database exception to
survive its own redelivery. It still **never commits**: the write is inside the caller's transaction
and a rollback erases it.

> ⚠ **The flush is not partial.** EF Core has no per-entity save, so anything else pending on the
> caller's unit of work is written at the same moment — in the same transaction, with the same
> rollback semantics. What changes is *when* a constraint violation in the caller's own change set
> surfaces: at the publish rather than at the commit.

**A replayed publication is absorbed silently** and `PublishAsync` returns the **existing** row's
identifier, which is the one a consumer's inbox deduplicates on. Note EF Core logs the rejected
`INSERT` at `Error` from its own category on every absorbed replay; that setting lives on your
`DbContext`, so this library cannot silence it.

**`OutboxMessageFactory.Create` is renamed `CreateNotification`**, with a new `CreateContract`
sibling. `Create` + `CreateContract` would read as "the default and the special case"; the two kinds
are peers. The factory also takes `TimeProvider` now.

> **Superseded within this same unreleased cycle** by *Changed — BREAKING: `OutboxMessageFactory`
> is internal*, above. The type left the public surface, so a consumer has no `CreateNotification`
> to call. Nothing here reached a released package, so for a consumer on `1.0.0-preview.4` the
> renamed-but-public state never existed. Kept because the reason the two methods are peers stands.

**The claim orders on `CreatedAtUtc`, not `OccurredOnUtc`.** Dispatch order must not depend on a
business timestamp the caller supplies — on the contract path it is an optional parameter of a
public method, so a backdated event could jump the whole queue indefinitely. `GetDeadLetteredAsync`
keeps `OccurredOnUtc`: operator triage wants the business fact. `IX_OutboxMessages_Dispatchable`
changes its trailing column to match.

**Retention will not purge a `Contract` row while its origin can still be dispatched.** The replay
key only rejects a duplicate while the row it produced is still in the table, and that window is a
*state*, not a duration — automatic replay is bounded by `MaxRetries × MaxRetryBackoff`, both
configurable, and an operator requeue of a dead-lettered origin is unbounded. `RetentionDays` keeps
its default of 7 and its meaning. The duplicate this prevents is the one nothing downstream can
recognise: a republished contract carries a *fresh* `MessageId`, so a consumer's inbox has never
seen it and the handler runs a second time with full side effects.

**Two behavioural changes on the row's shape.** `OutboxMessage.CorrelationId` is non-nullable, so an
unparseable correlation id becomes a fresh one instead of null. `OccurredOnUtc` is non-nullable, so
omitting it records the staging time at staging rather than deferring the fallback to the transport;
the `OccurrenceTimeNotSupplied` log line is the only remaining trace of the difference.

**Added.** `OutboxMessage.TraceParent` (nullable, 64) — captured at staging on contract rows only,
because that is the last moment the producing trace is current. It does not travel yet:
`MessageEnvelope` declares no such member, and adding one is additive when a transport needs it.

**Migration.**

```sql
-- The dedicated table had no relay: nothing ever drained it, so every row it holds is
-- undelivered by construction. Copy them first ONLY if you staged some and want them.
INSERT INTO "OutboxMessages"
    ("Id", "TenantId", "MessageKind", "ContractName", "Source", "OriginMessageId",
     "EventType", "Payload", "Status", "RetryCount", "OccurredOnUtc", "CreatedAtUtc",
     "ProcessedAtUtc", "LockedUntilUtc", "ClaimToken", "NextRetryAtUtc", "ErrorMessage",
     "DeadLettered", "CorrelationId", "CausationId", "TraceParent")
SELECT
    "Id", "TenantId", 'Contract', "ContractName", "Source", NULL,
    'unknown', "Data", 'Pending', "RetryCount",
    COALESCE("OccurredOnUtc", "CreatedAtUtc"), "CreatedAtUtc",
    "ProcessedAtUtc", "LockedUntilUtc", "ClaimToken", "NextRetryAtUtc", "ErrorMessage",
    "DeadLettered", COALESCE("CorrelationId", gen_random_uuid()), "CausationId", "TraceParent"
FROM "IntegrationEventMessages";

DROP TABLE "IntegrationEventMessages";

ALTER TABLE "OutboxMessages" ADD COLUMN "TraceParent" character varying(64) NULL;

DROP INDEX "IX_OutboxMessages_Dispatchable";
CREATE INDEX "IX_OutboxMessages_Dispatchable"
    ON "OutboxMessages" ("DeadLettered", "Status", "NextRetryAtUtc", "CreatedAtUtc");
```

> `EventType` is required and the retired table had no such column, hence the `'unknown'`
> placeholder: a copied row can still be addressed on the wire by its `ContractName`, which is the
> only identity that crosses a process anyway.

### Fixed — the causation chain was never built; it is now derived, not copied

`CausationId` was **null on every row of every path**, in every composition, since the module
shipped. `OutboxProcessor` and `InboxProcessor` each built the per-message `IExecutionContext` by
*copying* the dispatched row's own `CausationId` into it, so every row staged inside that scope
inherited one ancestor's causation — and since nothing in the module ever assigns a causation at the
root, that ancestor's value is null. The column, the `CausationId` value object,
`MessageEnvelope.CausationId` and `OutboxMessage.CausationId`'s own documentation ("recording which
message triggered this one") all described a link nothing produced.

**Both processors now derive it from the row being processed:**

| Site | Was | Is |
|---|---|---|
| `OutboxProcessor.DispatchAsync` | `message.CausationId` | `message.Id` |
| `InboxProcessor.HandleAsync` | `message.CausationId` | `message.MessageId` |

Everything staged inside a dispatch scope was caused by dispatching *that row*, so the cause is its
identity. The old value named the grandparent — one hop too far up. `CorrelationId` is unchanged and
still copied through verbatim: it identifies the chain, and only causation advances per hop.

On the inbox the cause is `MessageId`, **never `RowId`**. `RowId` is the local surrogate primary key
ADR-MSG-017 introduced so the claim can filter on one column; it is meaningless outside its own
table. `MessageId` is the end-to-end identity the producer assigned.

**Why it went unnoticed, and why it surfaced now.** Every causation test in the suite fed a value in
through a stubbed `IExecutionContext` and asserted it survived serialization — the plumbing, never
the derivation. The reentrant outbox is the first place a message *demonstrably* has a causal parent:
a contract published by a notification handler is caused by the notification row whose dispatch
produced it, and `OriginMessageHolder` was already carrying exactly that identity one statement
above. The two are kept separate on purpose: `OriginMessageId` is a **replay key** and may never
degrade, `CausationId` is a **trace link** and degrades to null when unparseable.

**Impact: additive.** `CausationId` is nullable on both entities and on `MessageEnvelope`, is in no
index, no key and no query filter, and nothing in the module branches on it — the only reads are
write-throughs into a new row or into an envelope. Rows already written keep their null. The one
visible change is that the value now reaches persisted rows and the wire: a consumer that had
inferred "`CausationId` is always null" will start seeing values on
`MessageEnvelope.CausationId`. No migration.

Covered end to end by `ReentrantOutboxTests` (the notification is asserted a root, the contract
asserted to name it) and per-processor by
`ProcessBatch_NamesTheDispatchedRowAsTheCauseOfWorkInItsScope` /
`ProcessBatch_NamesTheDeliveredMessageAsTheCauseOfTheHandlersWork`. All three verified by mutation.

### Fixed — a contract staged with deduplication off is now visible in the logs

`IntegrationEventLogs.Staged` (event 1200) gains `{OriginMessageId}`. A null origin does not
deduplicate, because nulls are distinct in `UX_OutboxMessages_Origin_ContractName`. Publishing
outside a dispatch legitimately produces one and is the common case; publishing from a scope that is
not the dispatch scope produces the same null and is a defect — and without this field the two were
indistinguishable in every log a running system emits.

`AlreadyPublished` (event 1202) takes `Guid?` rather than `Guid`, so the call no longer depends on an
invariant belonging to another package: `EfIntegrationEventWriter` rethrows instead of verifying when
the origin is null, but `IIntegrationEventWriter` is a port, and a second implementation would
otherwise have thrown `NullReferenceException` from inside the logging of a success.

### Fixed — recovered the step-1 api-reviewer corrections, and renamed `SourceMessageId`

**`OutboxMessage.SourceMessageId` is now `OutboxMessage.OriginMessageId`**, and
`UX_OutboxMessages_Source_ContractName` is now `UX_OutboxMessages_Origin_ContractName`. `Source`
already means *the emitting module* everywhere else in this package — `OutboxMessage.Source`,
`IntegrationEventMessage.Source` (as it then was; the type is deleted in this same release),
`IntegrationEventRegistration.Source`, and the log line reading
`as '{ContractName}' from '{Source}'`. Both notions land on the same entity once the dedicated
integration-event table is retired, so one of them had to take another word. The column is still
empty, which is the only reason this is a rename rather than a data migration.

**Why it is arriving late.** The api-reviewer raised it against the PR that added the column, and
the commit applying that review was pushed to the source branch two minutes *after* the PR had been
squash-merged and closed. A push to a merged PR's branch does not reopen it and produces no signal,
so the correction sat unmerged while three further PRs built on top. Recovered here in full, and
reconciled against what landed in between rather than replayed.

Also recovered, from the same review:

- **The provider narrowing is now declared on the public API.** `ApplyMessagingConfiguration` and
  `OutboxMessageConfiguration` carry it in XML docs, and the README states it beside the composition
  snippet. It was previously only in this CHANGELOG and one code comment, so a consumer had to read
  the release notes to learn their provider was unsupported.
- **`MessageKind.Notification = 0` / `Contract = 1`** carry explicit values, so the zero-value
  guarantee survives a reordering of the declarations rather than depending on one.
- **`OutboxMessage.CreatedAtUtc` is mapped explicitly** (`IsRequired`) instead of by convention. No
  behaviour change today; it is about to become the claim's ordering key.

**Migration.** For a released package this is a no-op: none of these columns has shipped, so the
migration published under *Added — outbox schema* below already carries the final names. If you
tracked `dev` and applied that migration before this entry existed, rename the column and the index
(`ALTER TABLE "OutboxMessages" RENAME COLUMN "SourceMessageId" TO "OriginMessageId";` and
`ALTER INDEX "UX_OutboxMessages_Source_ContractName" RENAME TO "UX_OutboxMessages_Origin_ContractName";`)
rather than letting EF generate a drop-and-add, which would drop the unique constraint.

### Changed — the MediatR package decorates instead of replacing, and routes on `MessageKind`

`MediatROutboxDispatcher` no longer deserializes every payload and branches on
`payload is INotification`. It reads `OutboxMessage.MessageKind`: a `Notification` row is published
in process, everything else is delegated inward **without being deserialized at all**.

- **A contract row never touches `IMessageSerializer` on this path.** Deserializing in front of
  `TransportOutboxDispatcher` would make dispatch depend on the producer's type graph — the one
  thing that does not cross a process boundary — reinstating the coupling that class was built to
  avoid while leaving it looking correct. This also removes the double deserialization the previous
  decorator performed on every integration event.
- **The disjointness assumption is gone.** Routing by CLR type required assuming `IIntegrationEvent`
  and `IDomainEventNotification` could never overlap; nothing enforced that. The column decides.
- **A `Notification` row whose payload is not an `INotification`** is now an `OutboxPayloadException`
  (dead-letter on first sight) rather than being delegated inward, where the inner would answer with
  a configuration fault telling the operator to install a package they already have.

### Changed — the outbox dispatcher seam has two slots, and registration order no longer matters

`AddTransportDispatcher()` now makes two registrations: the dispatcher under the keyed slot
`OutboxDispatcherKeys.Standard`, which only `MicroKit.Messaging` writes, plus an unkeyed `TryAdd`
forwarder. `AddMediatRDomainEvents()` removes unkeyed `IOutboxDispatcher` descriptors, takes that
slot, and resolves its inner through the key.

| Order | Before | After |
|---|---|---|
| transport then glue | correct | correct |
| glue then transport | **threw at registration**, and once `TryAdd` landed, silently left the transport dispatcher unregistered | correct |
| glue alone | threw at registration | correct, see below |
| glue twice | guarded by a marker descriptor nothing asserted | one descriptor, structurally |

`OutboxDispatcherKeys.Standard` is public API and a compatibility commitment: changing the string
unlinks a decorator from its inner with no compile error and no startup failure.

**A notification-only host is now a first-class composition.** `AddMediatRDomainEvents()` alone, no
transport method: the keyed lookup yields null, notifications dispatch, and a `Contract` row raises
`OutboxConfigurationException` — released, no retry consumed, drains once a transport is deployed.

Behavioural, both directions. Calling `AddTransportDispatcher()` **without** registering an
`IMessageTransport` now stops notification rows as well as contract rows, because the decorator
activates its keyed inner when constructed. Calling that method declares an intent to send
contracts; a host that only fans out notifications should not call it. See ADR-MSG-019.

> **Superseded within this same unreleased cycle**, in one word: notification rows are now
> *blocked* as well as contract rows, not *stopped* — the batch is released every cycle with no
> retry consumed and the worker keeps running (*Fixed — a dispatcher that cannot be activated no
> longer stops the outbox worker*, above). The advice stands.

### Removed — the in-process fan-out

- **`InProcessIntegrationDispatcher` is deleted.** It wrote inbox rows on the *producing* side,
  which is the confusion the contract-name indirection exists to remove. A `Contract` row now
  travels to a transport as a `MessageEnvelope` and the receiving side writes its own inbox rows.
- **`AddInProcessTransport()` is removed outright** — a breaking change on a preview package. It
  would otherwise have survived as a public method registering nothing but a JSON serializer.
  **Migration:** call `AddTransportDispatcher()`, or nothing at all for a notification-only host.
- The `IMessageSerializer` default moves to **`AddMicroKitMessaging()`**, which is where it belongs:
  that method registers `InboxProcessor` and `OutboxMessageFactory`, and both require one. The
  duplicate `TryAdd`s in `AddIntegrationEventPublishing()` and `AddMediatRDomainEvents()` are
  removed as unreachable — both are extensions on the builder `AddMicroKitMessaging()` returns.

### Changed — the inbox has no producer, and a registered handler now fails at boot

> ⚠ **Superseded within this same unreleased cycle** by *Added — the receiving seam* above.
> `IEnvelopeReceiver` writes the rows, `InboxIngestionValidator` is deleted, and
> `AddMessageHandler<,>()` does not fail at boot. **Nothing here reached a released package**, so
> the net effect for a consumer is that this state never existed. Kept because the reasoning below
> is why the seam is shaped the way it is, and because the removed test's replacement is named here.

`InProcessIntegrationDispatcher` held the only call to `IInboxWriter.AddAsync` in the module.
**Nothing writes an `InboxMessage` in this release.**

`InboxProcessor`, `InboxWorker`, `SharedDbInboxCoordinator`, both retention workers, all five inbox
store interfaces and the whole claim/settlement mechanism are **unchanged, still correct, and still
registered** — they simply have no producer, which is not the same as being broken. A host that
writes inbox rows itself can drive the entire drain, and the integration suite does exactly that.

**`AddMessageHandler<THandler, TEvent>()` therefore fails at startup.** A new
`InboxIngestionValidator` throws `InboxConfigurationException` naming the registered consumers and
the reason. Without it the gap is undetectable: no row is written, the processor claims nothing,
logs nothing above `Debug`, and reports a healthy empty queue indistinguishable from an idle one.
Like `IntegrationEventRegistryValidator` it is a hosted service, so it reaches a real host only —
containers built with `BuildServiceProvider()` in tests are unaffected. It is removed when the
receiving seam ships.

`Core_DoesNotDependOnIInboxWriter` pinned this and was **expected to fail** when that seam arrived.
It did, and was replaced by `NoOutboxDispatcherWritesInboxRows` — see the step-7 note on ADR-MSG-019.

**Removed test:** `InboxRedeliveryTests` — the fan-out was its entire subject. ADR-MSG-018 cited it
as the evidence blocking this deletion; ADR-MSG-019 records the five properties it proved, what the
transport now covers, and the one end-to-end assertion the receiving seam owes back. **That
assertion is now repaid** by `ReceivingSeamTests.Redelivery_ThroughTheSeam_CostsNoConsumerItsRow`.

See ADR-MSG-019.

### Added — outbox schema: message kind, contract name, replay natural key

The outbox becomes **reentrant**: one table, two natures of row, distinguished by an explicit column
rather than a CLR type test. A message may pass through the queue twice — once as a `Notification`
fanned out in process, once as a `Contract` handed to a transport.

- **`OutboxMessage.MessageKind`** (`Notification` | `Contract`) — the routing decision, declared on
  the row and queryable in SQL. Stored as a string: the column exists so an operator can ask what is
  in the queue, and an int discriminator is unreadable in `psql` or the Supabase dashboard.
- **`OutboxMessage.ContractName`** — the stable wire identity, e.g.
  `saasbtp.safety.constat-recorded.v1`. `EventType` cannot serve: it holds an assembly-qualified
  name the receiving process cannot resolve, so it works in process by accident and fails across a
  service boundary. `EventType` is now documented for what it is — a local deserialization detail.
- **`OutboxMessage.OriginMessageId`** — the `Id` of the outbox row whose dispatch produced this one.
  Deliberately **not** named after causation: `CorrelationId` and `CausationId` are tracing values
  that degrade to null when unparseable, and this one cannot, because a silent null switches
  deduplication off.
- **`UX_OutboxMessages_Origin_ContractName`** — unique over `(OriginMessageId, ContractName)`. A
  redelivered dispatch re-runs its handlers, which publish the same contract from the same origin
  row, so the second write collides instead of duplicating. This covers a crash occurring *after*
  the commit, which per-message settlement alone cannot.

Both new nullable columns are meaningful only for a `Contract` row. The pairing is not enforced at
that layer: the integration-event publisher is the only writer that will ever set them, so the
invariant belongs there, next to the code that knows the contract. A check constraint would have to
spell `MessageKind <> 'Contract'`, hardcoding an enum member name into the schema.

**Two handlers of one notification must not publish the same contract.** They would collide on this
key and the second would be absorbed as a duplicate. Forbidden by convention, not detected.

#### Provider support for the unique index

This index carries a **model invariant**, not a performance hint, so the module declares where it
holds rather than leaving a consumer to reconstruct it:

| Provider | Supported | Why |
|---|---|---|
| PostgreSQL | ✅ | Nulls are distinct in a unique index; `NULLS NOT DISTINCT` is opt-in (PG15+) and is not used |
| SQLite | ✅ | Same rule |
| **SQL Server** | ❌ **not supported** | Nulls compare **equal**, so at most one `(NULL, NULL)` row exists — the second notification row ever written is rejected |

Every notification row carries `(NULL, NULL)`, which is why the distinction decides the whole table.
The SQL Server failure is not visible at DDL time and not on the first row: it appears on the
*second* insert, in production, as a uniqueness violation on a column pair nobody connects to
notifications.

Note the scope on the supported providers too: a `NULL` on either side is distinct, so a contract
staged outside a dispatch does not deduplicate. Intended — the key guards the replay path, where an
origin row always exists.

**Migration** (PostgreSQL / SQLite):

```sql
ALTER TABLE "OutboxMessages" ADD COLUMN "MessageKind"     varchar(32)  NOT NULL DEFAULT 'Notification';
ALTER TABLE "OutboxMessages" ADD COLUMN "ContractName"    varchar(256) NULL;
ALTER TABLE "OutboxMessages" ADD COLUMN "OriginMessageId" uuid         NULL;

CREATE UNIQUE INDEX "UX_OutboxMessages_Origin_ContractName"
    ON "OutboxMessages" ("OriginMessageId", "ContractName");
```

`'Notification'` is the correct default rather than a convenient one: every row written before this
column existed came through the domain-event path and carries a notification payload. It is also the
zero value of the enum, so a row predating the column and a fixture omitting the property agree.

> Footnote, for anyone who must run this on SQL Server anyway: a filtered index
> (`WHERE "OriginMessageId" IS NOT NULL AND "ContractName" IS NOT NULL`) restores the behaviour. It
> is not shipped — `HasFilter` takes provider-specific SQL and this is the provider-neutral EF Core
> package — and it is a workaround you own, not a supported configuration.

### Added — the contract registry gains the `ContractName` → `Type` direction

`IntegrationEventRegistry` was publish-only: it answered `Type` → contract and nothing else. It now
answers both directions, which is the precondition for a transport to exist at all.

**Why the reverse direction is not optional.** A consumer receives a payload and a name. It does not
hold the producer's assembly, so `Type.GetType(assemblyQualifiedName)` cannot give it anything to
deserialize into — that works in process purely by accident. The map it needs is
`name → its own local type`: the local end of a binding whose other end is a string. Without it a
receiving process can only dead-letter everything it is sent.

- **`IntegrationEventRegistry.TryResolveLocalType(name, out type)` / `ResolveLocalType(name)`** — the
  reverse direction. Matching is **ordinal**: a contract name is a wire identity, not display text,
  and a culture-sensitive comparer silently resolves two distinct contracts to one local type.
  `ResolveLocalType` throws because an unbound name is *permanent* — it cannot become bound without
  a redeploy, so a drain path should dead-letter on first sight rather than spend a retry budget
  re-reaching a verdict it already reached.
- **`IntegrationEventRegistry.SubscribedContractNames`** — snapshot-testable, like `ContractNames`,
  and it matters more: in a service that only consumes, a renamed `[IntegrationEvent]` on a local
  type binds nothing, the old name simply stops arriving, and no publish-side snapshot notices.
- **`IntegrationEventSubscription`, `IntegrationEventSubscriptions`, `IntegrationEventSubscriptionBuilder`**
  — the consuming half of the composition, mirroring the publishing half.
- **`AddIntegrationEventSubscriptions(configure)`** — once per module, declaring the contracts that
  module *understands*. It takes **no `source`**, and that is structural rather than an oversight: a
  source names the module that *emitted* an event and is written onto the staged row as the emitter's
  identity. A consumer emitted nothing, so any value it supplied would be false data in the one
  column that must survive a module's extraction into its own service.
- **`AddIntegrationEventConsumption()`** — once per application. The registry and its startup
  validator and nothing else: a service that only consumes must not be handed a publisher it cannot
  legitimately use. It exists so that service still gets boot-time validation — otherwise its
  registry composes lazily on first resolve, which on a drain path is inside a handler, inside a
  transaction, where a duplicated contract name is misclassified as transient and retried forever
  against something no retry can fix. Safe alongside `AddIntegrationEventPublishing()` in either
  order: one `TryAdd`ed registry, one `TryAddEnumerable`d validator.

**Publishing a contract also binds its name.** `Publishes<T>()` makes that name resolvable to `T`
with no second declaration, so a modular monolith routes its own contracts for free. `Consumes<T>()`
is for a contract a module does not publish itself, and declaring both is a **no-op rather than a
conflict** — a module must not have to know whether its dependency happens to be in-process.

**One local type per contract name, per process.** Two *different* types claiming one name is a boot
failure, whichever side they come from. It has to be: a message is deserialized once, before any
fan-out, so a second claimant could only be honoured by picking arbitrarily — and structurally
compatible JSON yields a plausible wrong object rather than an error. Modules sharing a contract
share the type; per-consumer mirror types are not expressible.

**Not a breaking change.** `IntegrationEventRegistry`'s constructor gained a second parameter with no
compatibility overload — a default of `[]` would build a registry that resolves nothing by name and
dead-letters everything, which is the silent-success class this module refuses. It breaks nobody:
the type is absent from `1.0.0-preview.4` and has never shipped. The same applies to
`Resolve(Type)` → **`ResolveContract(Type)`**, renamed now that the registry answers in two
directions and `Resolve` alone no longer says which one is meant.

### Added — the transport seam: `IMessageTransport`, `MessageEnvelope`, `TransportOutboxDispatcher`

A message can now leave the process. Three pieces land together, and Core alone — with no MediatR
glue installed — finally has a defined, loud behaviour for every row it can meet.

- **`IMessageTransport`** — one method, `SendAsync(MessageEnvelope, CancellationToken)`. The seam a
  broker provider implements.
- **`MessageEnvelope`** — the wire format. See the compatibility note below.
- **`TransportOutboxDispatcher`** (Core, internal) — turns a `MessageKind.Contract` row into an
  envelope and hands it over. Registered by the new **`MessagingBuilder.AddTransportDispatcher()`**.

**`SendAsync` returning means the destination acknowledged the message.** Not that it was enqueued,
buffered, or fired and forgotten. `OutboxProcessor` marks the row `Published` on that return and
`Published` is terminal, so a transport that hands off asynchronously turns the mark into a lie: a
confirmation that never arrives becomes indistinguishable from one that did. RabbitMQ — return after
the publisher confirm; Azure Service Bus — after `SendMessagesAsync`; Kafka — after the delivery
report.

**No implementation of `IMessageTransport` ships in any MicroKit package**, and that is deliberate
rather than an omission. An in-process transport is meaningless until the receiving seam exists, and
one that returned successfully with nowhere to deliver would be the silent-success failure this
module treats as blocking. A broker provider supplies the implementation. Pinned by
`NoMicroKitPackageShipsAnIMessageTransportImplementation`, which asserts all four shipped assemblies
— Abstractions, Core, EntityFrameworkCore and the MediatR glue — because that is the claim being
made.

**With no transport registered, a contract row fails loudly and reversibly.** The dispatcher takes
`IMessageTransport` through its constructor, so the container fails while `OutboxProcessor` is
resolving the dispatcher — which that processor converts into `OutboxConfigurationException`. The
batch is released untouched, no retry budget is consumed, the rows stay `Pending`, and the worker
stops. This is deliberately not a startup validation: whether a transport is *needed* depends on
whether any contract row exists, which is data rather than composition, so a host publishing only
notifications must compose without one and must not fail at boot.

> **Superseded within this same unreleased cycle** by *Fixed — a dispatcher that cannot be
> activated no longer stops the outbox worker*, above. A missing transport is an activation failure:
> the batch is still released with no retry consumed and the rows still stay `Pending`, but nothing
> is rethrown and the worker keeps running, backing off. Nothing here reached a released package, so
> for a consumer the worker-stopping state never existed. Not deleted — the reasoning for the
> constructor dependency and against a startup validation stands.

#### Conformance obligation — owed by the first broker provider

The acknowledgement rule above cannot be enforced from this repository: no test here can observe
whether somebody else's `SendAsync` returned before its broker confirmed. It is therefore recorded
as a debt rather than left to be rediscovered.

> **The first broker provider owes a conformance test asserting that `SendAsync` does not return
> before the broker has acknowledged the message. A transport that fails it is unusable** —
> regardless of whether it compiles, and regardless of what its other tests show.

The consequence of not paying it is not a degraded transport but a silently lying one: every
`Published` mark in the producing system becomes false, and nothing downstream can detect it. No
conformance harness ships today because there is no provider to run one against, and one written
blind would only be designed twice. The obligation is repeated in `IMessageTransport`'s XML
remarks, which ship inside the package.

#### The envelope is a compatibility commitment — at the member level

Once a message has travelled, every member is something a deployed consumer must still read a year
later — including one built by someone who does not share this repository. Removing or renaming one
breaks every deployed consumer at once.

**What this package does not own is the byte encoding**, and the distinction is worth stating before
the first message travels rather than after. Nothing in MicroKit serializes an envelope:
`TransportOutboxDispatcher` hands the object to `IMessageTransport.SendAsync`, and the provider
behind that seam decides how it reaches the broker. Property casing, whether a null member is
written or omitted, and the `DateTimeOffset` format are a provider's decisions. So the member set is
what this type guarantees; the bytes are what a provider guarantees.

> **The first broker provider owes that decision explicitly** — casing, null omission, timestamp
> format — rather than inheriting whatever its serializer happens to default to. **Once one ships,
> its encoding is the de-facto standard** and every later provider matches it. A second provider
> that chooses differently splits the wire format in two while every member name still agrees, which
> is the harder version of this problem: nothing about the C# type looks wrong.

No canonical encoder ships today, deliberately — there is no provider to use one, and one written
with nothing to exercise it would only be designed twice.

| Member | Type | Why it travels |
|---|---|---|
| `MessageId` | `Guid` | The consumer's idempotency key. The **producing row's** id, so it is identical across every redelivery |
| `ContractName` | `string` | The only identity the receiving process can act on |
| `Source` | `string` | The emitting module — routing, provenance, and `(source, id)` uniqueness |
| `Payload` | `string` | The JSON, opaque, byte for byte |
| `TenantId` | `string?` | A consumer in a shared-database deployment cannot process a message without it |
| `CorrelationId` / `CausationId` | `Guid?` | The trace chain, at the boundary where it is least reconstructible |
| `OccurredOnUtc` | `DateTimeOffset` | The business timeline, not the relay's clock |

Deliberately absent: **`EventType`** (an assembly-qualified name is meaningless in the receiving
process — shipping it would invite `Type.GetType`, which works in a monolith and fails on
extraction), **`OriginMessageId`** (the producer's internal replay key), **a trace parent** (the
right thing to propagate, but `OutboxMessage` carries no such column yet, and a member that could
only ever be null is worse than an absent one), delivery bookkeeping, and an envelope version.

`Payload` being a `string` **commits the wire to a text payload**, recorded here as an accepted
constraint rather than left implicit: `IMessageSerializer.Serialize` returns a string, so the row
already holds text, and a JSON body is what every broker this module targets carries without
ceremony. A binary format later means base64 into that member or a second member beside it.

#### How a member is added to `MessageEnvelope`

Decided now, because `TraceParent` is already anticipated and the first addition would otherwise
make this decision by accident. **The primary constructor signature is frozen.** A new member is
declared as an `init` property in the record body, with a default:

```csharp
public sealed record MessageEnvelope(/* … unchanged … */)
{
    public string? TraceParent { get; init; }
}
```

Adding a parameter to the primary constructor instead would be source- *and* binary-breaking for
every `new MessageEnvelope(…)` call site — which is exactly where an inbound receiver builds one
from a broker message — and would change the deconstructor's arity with it. "Additive" holds on the
wire, where a consumer that does not know a member ignores it; it does not hold for a public
positional record, and conflating the two is how the first addition becomes a break. `with`
expressions, value equality and `System.Text.Json` treat a body-declared `init` property exactly as
they treat a positional one.

**The identifiers are `Guid`s, not the `MessageId` / `CorrelationId` / `CausationId` records used
everywhere else.** Those are positional wrappers, so a reflection-based serializer emits them as
`{"value":"…"}` — a C# detail a non-.NET consumer would read as `envelope.messageId.value` forever.
A `JsonConverter` was rejected because it would push the decision down into serializer
*configuration*, where a provider registering its own serializer, or a swap to the planned
source-generated one, silently drops it. The declared member type is the one part of the encoding
this package can fix from here, which is why it is the part worth spending: casing and null handling
belong to a provider, the shape of an identifier does not. Pinned by
`MessageEnvelope_SerializesToTheDeclaredWireShape` and
`MessageEnvelope_CarriesIdentifiersAsBareStrings`.

#### Routing, and why a notification is a configuration fault

| Row | Response |
|---|---|
| `Contract`, valid | envelope → `IMessageTransport.SendAsync` |
| `Contract`, no `ContractName` or `Source` | `OutboxPayloadException` — unaddressable, dead-letter |
| `Notification` | **`OutboxConfigurationException`** |
| unknown `MessageKind` | `OutboxPayloadException` |

A notification reaching the standard dispatcher is not a bad payload — the row is fine and would
dispatch correctly the moment `AddMediatRDomainEvents()` is called. It is a missing registration.
The classification decides whether a one-line omission in a composition root is recoverable:
`OutboxPayloadException` dead-letters on *first sight*, so it would silently dead-letter every
domain event in the system on the first poll, recoverable only by operator requeue.
`OutboxConfigurationException` releases the batch untouched and stops the worker, so the rows
survive and deploying the missing package drains them.

An **unknown** kind is the opposite, and the asymmetry is deliberate: `MessageKind` is persisted as
a string, so a later build or a hand edit can produce a value this build cannot interpret at all.
That is permanent for this deployment, so it dead-letters.

#### `OutboxConfigurationException` now has three origins, and the diagnostics say so

Before this release it had one: `IOutboxDispatcher` was not registered. It now has three, and the
messages an operator reads first were still describing only the first — which sends them to verify a
registration that is already in their composition root.

| Origin | Was reported as | Now |
|---|---|---|
| `IOutboxDispatcher` unregistered | "IOutboxDispatcher is not registered" | unchanged in substance |
| A **dependency** of a registered dispatcher unregistered — a transport dispatcher with no `IMessageTransport`, the **likeliest of the three** once `AddTransportDispatcher()` is composed | same text, which is false | names `IMessageTransport` and points at the inner exception, which carries the type the container could not supply |
| A dispatcher handed a row it structurally cannot serve — a `Notification` with no MediatR glue | same text, which is false | the dispatcher's own message already named `AddMediatRDomainEvents()`; the log headline no longer contradicts it |

`OutboxProcessorLogs.DispatcherUnresolvable` is renamed **`DispatchMisconfigured`** (internal to
Core) and its message names no particular registration, deferring to the exception it is logged
with. `EventId` 1006 is unchanged, so log-based alerting keyed on it is unaffected.

The test that pinned the old text now pins `IMessageTransport` instead: an assertion holding
misleading text in place is worse than no assertion, because it makes correcting the message look
like breaking a contract.

> **Superseded within this same unreleased cycle** by *Fixed — a dispatcher that cannot be
> activated no longer stops the outbox worker*, above. The second origin in the table is gone: a
> missing dependency of a registered dispatcher is an **activation failure** — released with no
> retry consumed, not rethrown, `DispatcherActivationFailed`, event 1009 — not
> `OutboxConfigurationException`. Two origins remain. The test that pinned `IMessageTransport` in the
> message no longer asserts text at all; it asserts the abort reason. `EventId` 1006 is unchanged.

#### Which layer may raise `OutboxConfigurationException`

`IMessageTransport`'s remarks forbade raising it "from here" on the grounds that the classification
belongs to service *resolution* — a rule `TransportOutboxDispatcher` itself does not follow, since it
raises the exception from a dispatch for a `Notification` row. The design is right; the doc was
stale, and read as written it would tell a provider author the classification is reserved to the
processor.

Stated correctly now, on both the interface and the exception: **a transport must never raise it**,
because by the time a transport runs the composition has already been proven adequate by the fact
that the transport was resolved and called. **A dispatcher may**, for a row it structurally cannot
serve in this composition. Both engine origins establish the fault before any delivery is attempted,
which is what distinguishes them from a runtime failure.

#### Nothing deserializes on the send path

`TransportOutboxDispatcher` takes no `IMessageSerializer` and no `IntegrationEventRegistry`. The
payload was serialized by this same process at staging, so materializing it would resolve a type,
build an object and re-serialize it to identical bytes — while making the send path depend on the
producer's type graph, which is precisely what does not cross a boundary. It would also make a
message unsendable whenever its CLR type moved assemblies between staging and dispatch, though the
bytes on the wire were fine. The receiver resolves the contract name to its own local type.

One consequence, stated so it is not met during an incident: this dispatcher **cannot detect a
malformed payload**, where `InProcessIntegrationDispatcher` can. A corrupt payload travels and
dead-letters at the consumer, in the consumer's inbox — the correct place, since the receiver is the
party that knows what the name should deserialize into, but it means a producer-side operator can
see a healthy queue during a consumer-side incident.

### Changed — BREAKING: `MessageEnvelope<T>` → `MessageEnvelope`

The generic envelope is replaced by a non-generic record. It had zero references anywhere — nothing
constructed, consumed or transmitted one — so the break is nominal, but it is an arity change on a
public type and is recorded as one.

The old shape was unusable as a wire format: it was generic over `T : IIntegrationEvent` and carried
a *deserialized instance*, so a sender holding JSON would have had to materialize an object purely
to re-serialize it, and `IMessageTransport` would have had to be generic or box. It had **no
`ContractName`** at all — the disqualifying omission, since without one a receiver has nothing to
resolve. Its `TenantId` was non-nullable, contradicting `OutboxMessage.TenantId` and ADR-MSG-008 §5.

### Added — `OutboxMessage.Source`

The emitting module, e.g. `/shop/orders`, mirroring `IntegrationEventMessage.Source` and its width.
Null on a notification row; `TransportOutboxDispatcher` enforces non-null on the contract path,
where the entity cannot.

It lands now rather than with the publisher because the envelope should ship complete **before the
first message travels**, and no contract row exists yet — the same "the table is empty" argument
that justified the `MessageKind` / `ContractName` / `OriginMessageId` columns. The publisher needs
the column regardless, so this is one migration instead of two.

**Stamped at staging, never resolved at dispatch.** Reading it from `IntegrationEventRegistry` when
the message is sent looks equivalent and is not: it would make the emitted source a function of the
composition running *now* rather than of what was staged, so a row staged before a rename would
travel under the new name. That is the defect ADR-MSG-018 removed by sourcing every field from the
row.

**Migration** (PostgreSQL / SQLite):

```sql
ALTER TABLE "OutboxMessages" ADD COLUMN "Source" varchar(256) NULL;
```

### Changed — `[IntegrationEvent]` rejects a blank contract name

`IntegrationEventAttribute` now calls `ArgumentException.ThrowIfNullOrWhiteSpace(contractName)`.
The guard sits on the attribute rather than in either builder, so one check covers publication and
consumption alike, and it fires inside the registration call that names the offending type.

The empty name is the case this is for, more than the null one. Null fails somewhere regardless; an
empty string is a perfectly usable dictionary key. Unguarded it bound, resolved, and travelled — an
event published under no wire identity at all, which a consumer could match only by having made the
same mistake. Note the value guarded here is the more consequential of the two on that call: `source`
was already validated this way.

### Fixed
- **Lost update under lease expiry.** `MarkPublishedAsync` / `MarkFailedAsync` / `DeadLetterAsync`
  filtered on `m.Id` alone, so a processor whose lease expired mid-dispatch silently overwrote the
  processor that legitimately re-claimed the message. Every terminal write now also filters on
  `ClaimToken`; a lost lease yields zero rows.
- **Silent success.** Those methods returned `Result.Success()` unconditionally, discarding the
  affected-row count. `ApplyOutcomesAsync` returns the row count and the processor logs a partial
  settlement; `RequeueAsync` returns `bool`.
- **Retention unreachable in single-tenant deployments.** `DeleteProcessedAsync` and
  `GetDeadLetteredAsync` took a non-nullable `tenantId` compared against a nullable `TenantId`, so
  rows with a null tenant never matched and the outbox grew without bound. Both now take `string?`,
  with `null` meaning every tenant.
- **Retention had no caller at all.** `DeleteProcessedAsync` was invoked by nothing and
  `RetentionDays` was read by nothing. `OutboxRetentionWorker` now runs one pass on a slow timer.
- **A missing `IOutboxDispatcher` registration burned the whole queue's retry budget.** It threw per
  message and was classified transient. It is now caught structurally as
  `OutboxConfigurationException`: the batch is settled with every message released, then the fault
  is rethrown and the worker stops.
- **Poison messages consumed the full retry budget** for a verdict reached on the first attempt.
  `OutboxPayloadException` dead-letters on first sight.
- **A broker outage failed all N messages, wrote N failure rows and consumed N retry budgets**, then
  repeated next tick. `OutboxTransportUnavailableException` abandons the batch and releases the
  remainder as `Released` — no retry consumed.
- **`Action<OutboxProcessorOptions>` was a silent no-op.** `OutboxProcessorOptions` had `init`-only
  accessors, so the configuration callback taken by `AddMicroKitMessaging` could not assign
  anything. Accessors are now `{ get; set; }`.
- **Deterministic back-off caused synchronised retries.** With several processor instances, messages
  that failed together retried together. Back-off is now
  `Uniform(0, min(2^RetryCount s, MaxRetryBackoff))` — full jitter.

### Changed — BREAKING (MicroKit.Messaging.MediatR)
- **`AddMediatRTransport()` is renamed `AddMediatRDomainEvents()`, with no `[Obsolete]` alias.** The
  old name was wrong twice: it transports nothing, and `Add{Provider}Transport()` is reserved by this
  module's naming rules for broker providers (`AddRabbitMqTransport`). The method contributes the
  outbox `IDomainEventsSink`, decorates `IOutboxDispatcher`, and replaces `INotificationPublisher` —
  three things, none of them a transport. Both packages are `1.0.0-preview.*` with zero external
  consumers, so the rename ships outright rather than accumulating a permanent alias.
  **Migration:** rename the call. Nothing else changes — same receiver, same signature, same
  position in the chain (ADR-MEDIATR-015).
- **The glue no longer registers an `IDomainEventsDispatcher`.** It contributes an
  `IDomainEventsSink` to the single core orchestrator in `MicroKit.MediatR` instead of registering a
  rival dispatcher, so the two packages can no longer disagree about which implementation wins —
  the race is gone rather than arbitrated. `DomainEventsDispatcher` becomes `OutboxDomainEventSink`
  and sheds the drain and handler-dispatch phases it used to duplicate; both types are
  `internal sealed`, so **no consumer-visible type changed**. **This requires MicroKit.MediatR from
  the same release** — the glue will not compile against a core without `IDomainEventsSink`
  (ADR-MEDIATR-014).

### Fixed
- **`AddInProcessTransport()` called after the MediatR glue silently disabled notification
  publishing.** It registered `IOutboxDispatcher`, `IMessagePublisher` and `IMessageSerializer` with
  a plain `Add`, so a later call appended a second `IOutboxDispatcher` descriptor; Microsoft DI
  resolves the last one, and `MediatROutboxDispatcher` was bypassed with no exception and no log.
  The outbox kept draining and reporting success while every domain-event notification went
  unpublished. All three registrations now use `TryAdd` — a transport supplies a default and
  abstains if something already holds the slot. The duplicate `IMessageSerializer` descriptor that
  stacked for the same reason is gone too.
- **Calling the MediatR glue twice double-wrapped the outbox dispatcher.** Its `LastOrDefault`
  descriptor hunt found its own factory registration on the second call and decorated it again,
  routing every outbox message through two decorators. The method is now idempotent: one sink
  (`TryAddEnumerable`), one decorator, one publisher replacement, however many times it is called
  (ADR-MEDIATR-015).

### Added
- `MicroKit.Messaging/README.md` — the module had none. Covers what the packages do, the complete DI
  composition that works, one end-to-end example, and what is stable versus still moving.
- `OutboxClaim`, `OutboxOutcome` + `OutboxOutcomeKind`, `OutboxBatchResult` + `OutboxBatchAbortReason`.
- `OutboxPayloadException`, `OutboxTransportUnavailableException`, `OutboxConfigurationException`.
- `IOutboxAdminStore` and `IOutboxRetentionStore` — split out of `IOutboxProcessorStore` (ISP).
- `OutboxMessage.ClaimToken` (`Guid?`), plus `IX_OutboxMessages_Dispatchable` and
  `IX_OutboxMessages_ClaimToken`.
- `IComparable<T>` on `MessageId`, `CorrelationId` and `CausationId` — the claim sorts candidate ids
  for deterministic lock ordering, and a positional record derives no ordering.
- Adaptive worker cadence, driven by `OutboxBatchResult`.
- `OutboxRetentionWorker`.
- `OutboxProcessorOptions`: `MaxPollingInterval`, `TransportUnavailableBackoff`, `MaxRetryBackoff`,
  `OutcomeFlushTimeout`, `MaxErrorMessageLength`, `RetentionInterval`.
- `TimeProvider` and `Random` registered via `TryAddSingleton`, injected into the processor and
  store so back-off is testable without a wall clock.

### Fixed — inbox

- **A redelivery dead-lettered a correctly delivered message.** `IInboxStore.AddAsync` reported its
  *nominal* outcome — "already present, nothing done" — by throwing. Under at-least-once delivery a
  redelivery needs no failure at all; one expired lease after a crash produces it. Nothing caught
  the exception, so it reached `OutboxProcessor`, was classified a transient dispatch failure, and
  retried into the same duplicate until the message dead-lettered. `IInboxWriter.AddAsync` now
  returns `InboxWriteResult`, and `InProcessMessagePublisher` treats `AlreadyPresent` as a
  successful skip.
- **A duplicate on one consumer silently lost the rows of every later consumer.** One event fans out
  to one row per consumer; the escaping exception ended the whole publish, so consumers 3..N never
  got their row at all — a partial redelivery becoming permanent loss. The publisher now
  `continue`s.
- **`MarkProcessingAsync` was not a lease.** No eligibility predicate, `void` return: an
  unconditional write. Two processors could both "acquire" the same row, both invoke the handler,
  and neither could tell — in the component whose entire job is deduplication. Replaced by
  `ClaimBatchAsync`, which replays the eligibility predicate inside a single `UPDATE`.
- **Lost update on every terminal inbox write.** `MarkProcessedAsync` / `MarkFailedAsync` /
  `DeadLetterAsync` filtered on the compound key alone, so a processor whose lease had expired
  overwrote the one that legitimately re-claimed the row. Every write now filters on `ClaimToken`.
- **Silent success.** All three returned `Result.Success()` regardless of affected rows.
  `ApplyOutcomesAsync` returns the row count and the processor logs a partial settlement;
  `RequeueAsync` returns `bool`.
- **A missing handler registration killed the whole batch.** Handler resolution sat outside the
  `try`, so it threw straight out of `ProcessBatchAsync`: every lease stranded until expiry, and the
  worker classified it transient and retried forever. It is now caught structurally as
  `InboxConfigurationException`; the batch is settled with every row released, then the fault is
  rethrown and the worker stops.
- **Two permanent failures burned the full retry budget.** An unregistered `ConsumerType` and a
  payload that will not deserialize each took `MaxRetries` attempts with exponential back-off for a
  verdict fixed at the first. Both now raise `InboxPayloadException` and dead-letter on first sight.
- **An unknown consumer settled an unleased row.** The registry check ran before any lease was
  taken, yet the failure policy wrote anyway. The check now runs inside the claimed batch, so every
  write is under a live claim.
- **A downstream outage failed all N rows, wrote N failure rows and consumed N retry budgets**, then
  repeated next tick. `InboxDependencyUnavailableException` abandons the batch and releases the
  remainder as `Released` — no retry consumed.
- **`AddAsync` poisoned the context on a duplicate.** The rejected entity stayed tracked as added, so
  the next `SaveChangesAsync` retried the same failing insert — one duplicate broke every later
  write on that context. It is detached before rethrowing.
- **Inbox retention was unreachable and had no caller.** There was no `DeleteProcessedAsync` at all,
  so the table grew without bound. `IInboxRetentionStore` and `InboxRetentionWorker` now exist, and
  `GetDeadLetteredAsync` takes `string?` so a single-tenant deployment — where every row has a null
  tenant — matches.
- **`Action<InboxProcessorOptions>` was a silent no-op**, the same `init`-only defect the outbox
  options carried. Accessors are now `{ get; set; }`.
- **The transactional guarantee silently did not exist under `QueryTrackingBehavior.NoTracking`.**
  `StageProcessedAsync` did not state its tracking mode — the one query in `EfInboxStore` that
  needs tracking, while the other four all say `AsNoTracking()`. On a consumer `DbContext` with
  that ordinary global setting the row came back untracked, the mark reached nothing, and
  `IsMarkUncommitted` reported it committed: the batch returned `Processed` while the row kept its
  claim token and replayed on every pass, never incrementing `RetryCount` and never
  dead-lettering. Now `AsTracking()`, and pinned by `InboxSettlementGuaranteeTests`.
- **`IsMarkUncommitted` read a discarded mark as a committed one.** An absent or detached entry
  was treated as "nothing pending, therefore saved" — literally true and operationally wrong: a
  handler calling `ChangeTracker.Clear()` throws the staged mark away, and nothing is pending
  precisely because the write was discarded. Absent now means uncommitted, so the failure costs a
  redundant deferred write and a warning instead of a silent infinite replay.
- **The inbox had no jitter at all.** Back-off is now
  `Uniform(0, min(2^RetryCount s, MaxRetryBackoff))`, computed by the processor rather than the
  store so it is testable without a database.

### Added — inbox

- `InboxClaim`, `InboxOutcome` + `InboxOutcomeKind`, `InboxBatchResult` + `InboxBatchAbortReason`,
  `InboxMessageKey`, `InboxWriteResult`.
- `InboxPayloadException`, `InboxDependencyUnavailableException`, `InboxConfigurationException`.
- `IInboxWriter`, `IInboxProcessorStore`, `IInboxSettlementStore`, `IInboxAdminStore`,
  `IInboxRetentionStore` — `IInboxStore` split five ways (ISP).
- `InboxMessage.RowId` (`Guid`, the new primary key) and `InboxMessage.ClaimToken` (`Guid?`), plus
  `UX_InboxMessages_MessageId_ConsumerType`, `IX_InboxMessages_Processable`,
  `IX_InboxMessages_ClaimToken` and `IX_InboxMessages_TenantId_ProcessedAt`.
- Adaptive inbox worker cadence, driven by `InboxBatchResult`.
- `InboxRetentionWorker`, and `InboxMetrics` (`microkit.inbox.messages.added` /
  `.deduplicated`; subscribe with `AddMeter(InboxMetrics.MeterName)`).
- `InboxProcessorOptions`: `MaxPollingInterval`, `DependencyUnavailableBackoff`, `MaxRetryBackoff`,
  `OutcomeFlushTimeout`, `MaxErrorMessageLength`, `RetentionDays`, `RetentionInterval`.
- `TimeProvider` and `Random` injected into `InboxProcessor`; `TimeProvider` into
  `EfInboxStore<TContext>`.

### Changed — BREAKING (inbox)

1. `IInboxStore` is **removed**, split into `IInboxWriter`, `IInboxProcessorStore`,
   `IInboxSettlementStore`, `IInboxAdminStore` and `IInboxRetentionStore`.
2. `IInboxWriter.AddAsync` returns `ValueTask<InboxWriteResult>` instead of `ValueTask`.
   **This breaks fewer callers than it looks.** `await writer.AddAsync(message, ct);` compiles
   unchanged — discarding the value of an awaited expression used as a statement is legal C# and
   raises no diagnostic, even under `TreatWarningsAsErrors`. Only a caller that assigned the
   returned `ValueTask` to a variable, or converted it with `.AsTask()`, has to change.
   So **nothing in the type system stops you ignoring the result**, and an earlier draft of this
   note claimed otherwise. If you ignore it, a rising deduplication rate — the signal of a lease
   set too short or a consumer stalling — becomes invisible in your logs. The enforcement that
   actually exists is `InboxMetrics`: `microkit.inbox.messages.deduplicated` is recorded on the
   ingestion path whether or not the caller inspects the return value. Subscribe to it.
3. `IInboxProcessor.ProcessBatchAsync` returns `ValueTask<InboxBatchResult>` (ADR-MSG-017).
4. `IInboxCoordinator.ExecuteAsync` returns `ValueTask<InboxBatchResult>` (ADR-MSG-017). Together
   with (3) this closes the inbox half of ADR-MSG-014, which ADR-MSG-015 left dated as debt.
5. `InboxProcessor` and `EfInboxStore<TContext>` take new constructor dependencies
   (`TimeProvider`, and `Random` for the processor).
6. `InboxMessage` gains `RowId` and `ClaimToken`, and **the primary key moves to `RowId`** — see
   the migration below, which is not optional.
7. `InboxProcessorOptions` — `init` accessors become `set`.
8. **`BatchSize` 20 → 100 and `MaxRetries` 10 → 5 are behavioural changes**, not merely new
   defaults. Both bind unchanged from existing configuration but halve the retry budget.
9. `InboxProcessorOptions.RetentionDays` defaults to **30, not the outbox's 7, and the asymmetry is
   deliberate.** On the outbox, deleting early loses history; on the inbox it loses the
   deduplication guarantee, because the table only deduplicates messages it still holds. The window
   must exceed the maximum plausible redelivery delay of every upstream transport.

### Migration — inbox schema

**Two structural changes, not one: the claim token *and* the primary key.** A consumer who applies
only `claim_token` gets a schema the code cannot query.

**Drain the inbox before migrating.** Stop the workers and let the table empty. Rows sitting in
`Processing` when the primary key changes are the one case with no clean answer. On a table of any
size steps 1 and 3 take an `ACCESS EXCLUSIVE` lock.

```sql
-- 1. Surrogate key. Populate existing rows before making it NOT NULL.
ALTER TABLE inbox_messages ADD COLUMN row_id uuid;
UPDATE inbox_messages SET row_id = gen_random_uuid() WHERE row_id IS NULL;
ALTER TABLE inbox_messages ALTER COLUMN row_id SET NOT NULL;

-- 2. Recreate the dedup gate BEFORE dropping the primary key, so the table is never left
--    without one. Dropping first would leave a window, however short, in which duplicate
--    ingestion is accepted. A redundant unique index alongside the PK is allowed.
CREATE UNIQUE INDEX ux_inbox_messages_message_id_consumer_type
    ON inbox_messages (message_id, consumer_type);

-- 3. Swap the primary key. Confirm the existing constraint name first:
--      SELECT conname FROM pg_constraint
--      WHERE conrelid = 'inbox_messages'::regclass AND contype = 'p';
ALTER TABLE inbox_messages DROP CONSTRAINT pk_inbox_messages;
ALTER TABLE inbox_messages ADD  CONSTRAINT pk_inbox_messages PRIMARY KEY (row_id);

-- 4. Claim token.
ALTER TABLE inbox_messages ADD COLUMN claim_token uuid NULL;
CREATE INDEX ix_inbox_messages_claim_token ON inbox_messages (claim_token);

-- 5. Claim path, ordered by received_at_utc.
CREATE INDEX ix_inbox_messages_processable
    ON inbox_messages (dead_lettered, status, next_retry_at_utc, received_at_utc);

-- 6. Retention.
CREATE INDEX ix_inbox_messages_tenant_id_processed_at
    ON inbox_messages (tenant_id, processed_at_utc);
```

> The EF Core configuration ships **unfiltered** indexes because `HasFilter` takes
> provider-specific SQL and `MicroKit.Messaging.EntityFrameworkCore` is the provider-neutral
> package. A consumer writing their own DDL should prefer the partial forms
> (`WHERE claim_token IS NOT NULL`, `WHERE dead_lettered = false`).

### Changed — BREAKING (outbox)
1. `IOutboxProcessorStore` — five methods replaced by `ClaimBatchAsync` + `ApplyOutcomesAsync`;
   three moved to `IOutboxAdminStore` / `IOutboxRetentionStore`.
2. `IOutboxProcessor.ProcessBatchAsync` — returns `ValueTask<OutboxBatchResult>` (ADR-MSG-015).
3. `IOutboxCoordinator.ExecuteAsync` — returns `ValueTask<OutboxBatchResult>` (ADR-MSG-015).
4. `OutboxProcessor` and `EfOutboxStore<TContext>` — new `TimeProvider` (and, for the processor,
   `Random`) constructor dependencies.
5. `OutboxMessage` — new `ClaimToken` property; requires
   `ALTER TABLE ... ADD COLUMN claim_token uuid NULL` for consumers who own their DDL.
6. `OutboxProcessorOptions` — `init` accessors become `set`.
7. **`BatchSize` 20 → 100 and `MaxRetries` 10 → 5 are behavioural changes, not merely new
   defaults.** Both bind unchanged from existing configuration but halve the retry budget.
8. `MediatROutboxDispatcher` and `InProcessIntegrationDispatcher` throw `OutboxPayloadException`
   instead of `InvalidOperationException` on an unresolvable or malformed payload.

### Added — integration event publishing

The first half of the integration-event path: a notification handler states that a domain fact
becomes a published contract, and the row is staged durably in the handler's own transaction.
Nothing delivers it yet — the relay, the envelope and the broker adapters are the transport lot.

See ADR-MSG-018.

- **`IIntegrationEventPublisher`** — `PublishAsync<TEvent>(evt, occurredOnUtc, ct)` returns the
  assigned `MessageId`. It **stages and never commits**: if the caller's transaction rolls back,
  the event was never published. Same contract `IOutboxWriter.AddAsync` has one transaction
  earlier.
- **`[IntegrationEvent("name.v1")]`** — mandatory on every published event. The CLR type name
  cannot serve as a wire identity: a consumer in another service holds a different type in a
  different assembly, and a namespace rename would invalidate rows already in flight.
- **`IntegrationEventMessage`** and its own table. Metadata lives in columns so a claim can filter
  and order without parsing JSON. Two timestamps, deliberately: `CreatedAtUtc` (staging, always
  set, what a claim orders on) and `OccurredOnUtc` (the business fact, optional). Ordering on the
  business timestamp would let a backdated event jump the queue.
- **Per-module registration.** `AddIntegrationEventContracts(source, …)` once per module,
  `AddIntegrationEventPublishing()` once per application, `AddEfCoreIntegrationEvents<TContext>()`
  for the staging writer. The `source` is stored per registration, not in a shared singleton that
  the last module to register would overwrite for all the others. Composing every module into one
  registry is also what makes a cross-module contract-name collision detectable at all.
- **Startup validation.** A duplicated contract name fails at boot, not on the one code path that
  emits that event — where it would roll back a transaction and be retried forever as a transient
  failure.

**A handler must publish inside a transaction it opened, and `CommitAsync` alone is not that.**
`IUnitOfWork.CommitAsync` is a bare `SaveChangesAsync` running under the provider's implicit
per-call transaction, which never appears as an open one. Publishing therefore belongs inside
`ITransactionalContext.ExecuteAsync`; `IntegrationEventPublishException` says so at the point of
failure, and `IIntegrationEventPublisher` carries a worked example.

### Fixed

- **`IExecutionContext` reached constructor injection for the first time.** The per-message
  execution scope exposed the message-row context by wrapping the scope's `IServiceProvider`, and
  that wrapper is consulted only for a direct `GetService` call — Microsoft DI activates
  constructor dependencies from its own scope and never sees it. Every service taking
  `IExecutionContext` as a constructor parameter therefore received the default registration: a
  fresh `CorrelationId` with a null `TenantId`. Cascade outbox rows written by
  `OutboxDomainEventSink` lost their tenant and had their correlation chain severed at exactly the
  hop this module exists to preserve. `IExecutionContext` now resolves through a scoped
  `ExecutionContextHolder` that the scope factory populates, so constructor injection sees the
  message row. The `PassThroughExecutionScopeFactory` docs, which described the old behaviour as a
  permanent defect, are corrected.

### Changed — BREAKING (in-process transport withdrawn)

- **`IMessagePublisher` and `InProcessMessagePublisher` are deleted.** The fan-out they performed —
  one `InboxMessage` per registered consumer — moves into `InProcessIntegrationDispatcher`, with
  **every field taken from the `OutboxMessage` row** rather than from the event instance.
  Behaviour is unchanged; the metadata source is not.

  This closes a latent bug. The inbox deduplicates on `(MessageId, ConsumerType)`, and that
  `MessageId` must be stable across redeliveries of the same outbox row. Reading it off the
  deserialized event survived that only by accident: the same payload happens to deserialize to
  the same value, but nothing guaranteed it — not the contract, not the serializer, and not an
  event type free to compute its identity in a property initializer.

  **Migration:** none for consumers who compose with `AddInProcessTransport()`, which keeps its
  `IMessageSerializer` and `IOutboxDispatcher` registrations. A consumer who implemented
  `IMessagePublisher` themselves has no replacement in this release; the transport seam arrives
  with the transport libraries.

- **`IIntegrationEvent` loses every member and becomes a bare marker**, keeping its `IEvent` base.
  `MessageId`, `TenantId`, `CorrelationId`, `CausationId` and `OccurredOnUtc` are gone. They
  existed only because `IMessagePublisher` had no other metadata source, and every one of them
  also existed as a column on the message row with nothing keeping the two in agreement — a
  discrepancy nothing detects, on the field that governs isolation.

  **Migration:** delete those members from your event types. They are inert the moment the
  interface stops declaring them, so the compiler will point at each one (CA1822 on any that were
  expression-bodied). Metadata is assigned at staging from the ambient `IExecutionContext`.

  Both packages are `1.0.0-preview.*` with no external consumers, so both breaks ship outright
  rather than accumulating a permanent shim. After `1.0.0` neither is available at any reasonable
  cost.

### Migration — integration event schema

One new table. Nothing existing changes, so this is additive and needs no downtime.

Consumers who call `modelBuilder.ApplyMessagingConfiguration()` and generate their own EF
migrations need no manual step — the configuration is applied automatically. The DDL below is for
consumers who own their schema, and is the script EF Core emits for this model on PostgreSQL,
reproduced verbatim rather than transcribed.

```sql
CREATE TABLE "IntegrationEventMessages" (
    "Id" uuid NOT NULL,
    "ContractName" character varying(256) NOT NULL,
    "Source" character varying(256) NOT NULL,
    "Data" text NOT NULL,
    "TenantId" character varying(256),
    "CorrelationId" uuid,
    "CausationId" uuid,
    "TraceParent" character varying(64),

    -- Two timestamps, deliberately. CreatedAtUtc is when the row was staged and is always set;
    -- OccurredOnUtc is when the fact happened and is null when the caller did not say. A claim
    -- orders on the first — ordering on the second would let a backdated event jump the queue
    -- and make queue order depend on caller-supplied data.
    "CreatedAtUtc" timestamp with time zone NOT NULL,
    "OccurredOnUtc" timestamp with time zone,

    -- Status answers "where is this now"; DeadLettered answers "was it ever given up on".
    -- Orthogonal on purpose: a single Failed status would lose the second answer the moment a
    -- requeue moved the row back to pending. A dead-lettered row reads Pending + flag set.
    "Status" character varying(32) NOT NULL,
    "DeadLettered" boolean NOT NULL,

    "RetryCount" integer NOT NULL,
    "NextRetryAtUtc" timestamp with time zone,
    "LockedUntilUtc" timestamp with time zone,
    "ClaimToken" uuid,
    "ProcessedAtUtc" timestamp with time zone,
    "ErrorMessage" character varying(2048),
    CONSTRAINT "PK_IntegrationEventMessages" PRIMARY KEY ("Id")
);

-- The claim path: not dead-lettered, pending or past its back-off deadline, oldest staged first.
CREATE INDEX "IX_IntegrationEventMessages_Dispatchable"
    ON "IntegrationEventMessages" ("DeadLettered", "Status", "NextRetryAtUtc", "CreatedAtUtc");

-- Read-back by token, and lease recovery after a crashed relay.
CREATE INDEX "IX_IntegrationEventMessages_ClaimToken"
    ON "IntegrationEventMessages" ("ClaimToken");

-- Retention sweeps delivered rows by age.
CREATE INDEX "IX_IntegrationEventMessages_TenantId_ProcessedAt"
    ON "IntegrationEventMessages" ("TenantId", "ProcessedAtUtc");
```

> The EF Core configuration ships **unfiltered** indexes because `HasFilter` takes
> provider-specific SQL and `MicroKit.Messaging.EntityFrameworkCore` is the provider-neutral
> package. A consumer writing their own DDL should prefer the partial forms
> (`WHERE "ClaimToken" IS NOT NULL`, `WHERE "DeadLettered" = false`).

> ⚠ Identifier casing differs from the inbox migration published above, and the divergence is
> pre-existing rather than introduced here: the shipped EF configuration emits quoted PascalCase
> identifiers, while that earlier SQL block is snake_case. This block matches the code. See
> `L0-FINDINGS.md` #24.

## [1.0.0-preview.4] — 2026-06-27

### Packages Released
- `MicroKit.Messaging.Abstractions`
- `MicroKit.Messaging`
- `MicroKit.Messaging.EntityFrameworkCore`
- `MicroKit.Messaging.MediatR`

### Added
#### MicroKit.Messaging.Abstractions
- `IIntegrationEvent` — typed integration event contract (standalone, no Domain dependency — ADR-MSG-001)
- `IMessagePublisher` — outbound message publishing contract
- `IMessageHandler<T>` — inbound message handling contract
- `IOutboxWriter` — write-side outbox contract (`AddBatchAsync`)
- `IOutboxProcessorStore` — processor-side outbox contract (lease, ack, dead-letter)
- `IInboxStore` — inbox deduplication contract
- `OutboxMessage` / `InboxMessage` — sealed classes (EF Core mutable)
- `MessageEnvelope<T>` — sealed record
- `MessageId`, `CorrelationId`, `CausationId` — strong-typed value objects (sealed record)
- `OutboxMessageStatus` / `InboxMessageStatus` — enums

#### MicroKit.Messaging
- `OutboxMessageFactory` — builds `OutboxMessage` from integration events
- `InProcessMessagePublisher` — in-process synchronous publisher
- `InProcessIntegrationDispatcher` — in-process integration event dispatcher
- `OutboxProcessor` / `InboxProcessor` — polling processors (ADR-MSG-002)
- `IMessageSerializer` / `SystemTextJsonMessageSerializer` — JSON serialization (ADR-MSG-003)
- `IExecutionScopeFactory` integration via `MicroKit.Execution.Abstractions` (ADR-EXEC-001)
- DI extensions

#### MicroKit.Messaging.EntityFrameworkCore
- `EfOutboxStore<TContext>` — `IOutboxWriter` + `IOutboxProcessorStore` (atomic lease via `ExecuteUpdateAsync`, stale-lease recovery, dead-letter — ADR-MSG-002)
- `EfInboxStore<TContext>` — `IInboxStore` (dedup via unique constraint + `DbUpdateException`)
- `OutboxMessageConfiguration` / `InboxMessageConfiguration` — EF Core entity configs
- `ModelBuilderExtensions.ApplyMessagingConfiguration()`
- `MessagingBuilderExtensions.AddEfCoreOutbox<TContext>()`

#### MicroKit.Messaging.MediatR
- `DomainEventsDispatcher` — dispatches domain events to handlers and outbox (ADR-MEDIATR-009)
- `IDomainEventNotificationFactory` — creates `IDomainEventNotification<T>` from domain events
- `IDomainEventHandlerDispatcher` — dispatches to `IDomainEventHandler<T>` (sync, in-transaction)
- MediatR glue for outbox-based async dispatch (P4 pipeline)

### Notes
- `preview.1` through `preview.3` were taken on NuGet.org by a previous implementation
- This is the first release of the new implementation
