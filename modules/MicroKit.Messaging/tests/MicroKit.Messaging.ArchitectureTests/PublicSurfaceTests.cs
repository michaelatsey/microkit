namespace MicroKit.Messaging.ArchitectureTests;

/// <summary>
/// Pins the complete public surface of the four shipped assemblies to an explicit allow-list
/// (#185).
/// </summary>
/// <remarks>
/// <para>
/// Before #185 <c>MicroKit.Messaging.Abstractions</c> published 54 types in one flat namespace, so
/// an application developer met the engine's internals — coordinators, processors, nine store
/// contracts, the mutable EF rows and the batch plumbing — instead of the eight types it uses, and
/// every internal change was a public break. The split is only worth anything if widening it again
/// costs a deliberate edit here, which is what these tests are for.
/// </para>
/// <para>
/// <b>Every namespace of every assembly is pinned, not just the two interesting ones.</b> A test
/// that watched only <c>MicroKit.Messaging</c> and <c>MicroKit.Messaging.Spi</c> would stay green
/// while a public type appeared in <c>.Processing</c>, <c>.Registry</c>, <c>.Options</c> or
/// <c>.Publishing</c> — and <c>.Processing</c> and <c>.Registry</c> expose nothing at all today,
/// which is precisely the property most easily lost by accident.
/// </para>
/// <para>
/// <b>Why <see cref="Assembly.GetExportedTypes"/>.</b> It is the runtime's own definition of the
/// visible surface — exactly the types reachable from outside the assembly — so it needs no
/// predicate of ours to approximate it. In particular it keeps the two cases a bare
/// <c>IsPublic &amp;&amp; !IsNested</c> gets wrong: a public type nested in a public one IS
/// reachable surface and is included; a public type nested in an internal one is not and is left
/// out.
/// </para>
/// <para>
/// <b>Why not NetArchTest's <c>Types.InAssembly(...).GetTypes()</c>.</b> It enumerates with
/// Mono.Cecil and then resolves every type definition back through <see cref="Type.GetType(string)"/>.
/// Under <c>--collect:"XPlat Code Coverage"</c> coverlet rewrites each instrumented assembly to
/// carry a tracker type whose name that round trip cannot resolve, so every test here threw
/// <see cref="TypeLoadException"/> in CI while passing locally. Reflection reads the same metadata
/// the runtime already loaded and has no name to re-resolve.
/// </para>
/// <para>
/// Assertions run in both directions: an unexpected type fails, and an allow-list entry that no
/// longer exists fails too. A snapshot that only caught additions would quietly rot into a list of
/// types that are not there any more.
/// </para>
/// </remarks>
public sealed class PublicSurfaceTests
{
    private static readonly Assembly AbstractionsAssembly = typeof(IIntegrationEvent).Assembly;
    private static readonly Assembly CoreAssembly = typeof(MessagingBuilder).Assembly;
    private static readonly Assembly EfCoreAssembly = typeof(ModelBuilderExtensions).Assembly;
    private static readonly Assembly MediatRGlueAssembly = typeof(MessagingMediatRExtensions).Assembly;

    /// <summary>
    /// The application surface: what a developer who publishes and handles integration events
    /// touches, and nothing else. Eighteen types from Abstractions, five composition-root types
    /// from Core.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the allow-list issue #185 asks for by name. It spans two assemblies because
    /// <c>MicroKit.Messaging</c> is the <c>RootNamespace</c> of both the contracts package and the
    /// implementation package.
    /// </para>
    /// <para>
    /// #186 widened it deliberately: the bus (<c>IMessageBus</c>, <c>IEventPublisher</c>,
    /// <c>PublishOptions</c>), the handler's <c>MessageContext</c>, <c>MessageContractAttribute</c>
    /// replacing <c>IntegrationEventAttribute</c>, the send and receive middleware and the scope
    /// initializer a host registers (with their two context types), the handler-raised
    /// <c>PermanentMessageException</c> — so a handler never references the SPI — and, from
    /// Core, the <c>InMemoryBroker</c> a host may supply.
    /// </para>
    /// <para>
    /// #187 narrowed it: one entry point, so <c>IntegrationEventServiceCollectionExtensions</c> and
    /// its two fluent builders are gone; <c>MessagingOptions</c> joins the options namespace.
    /// </para>
    /// </remarks>
    [Fact]
    public void TheApplicationSurface_MatchesTheSnapshot()
    {
        string[] expected =
        [
            // Abstractions — the contracts an application names. InboxDependencyUnavailableException
            // and PermanentMessageException are here, not in Spi: a handler is their ONLY source,
            // and the engine catches them.
            "IEventPublisher",
            "IIntegrationEvent",
            "IMessageBus",
            "IMessageHandler`1",
            "IMessageReceiveMiddleware",
            "IMessageScopeInitializer",
            "IMessageSendMiddleware",
            "InboxDependencyUnavailableException",
            "IntegrationEventConfigurationException",
            "IntegrationEventPublishException",
            "MessageContext",
            "MessageContractAttribute",
            "MessageId",
            "MessageReceiveContext",
            "MessageStoreKey",
            "MessageSendContext",
            "PermanentMessageException",
            "PublishOptions",
            // Core — composition, diagnostics, and the in-memory broker a host may supply.
            "InMemoryBroker",
            "MessagingBuilder",
            "MessagingDiagnostics",
            "ServiceCollectionExtensions",
        ];

        var actual = VisibleTypeNamesIn("MicroKit.Messaging", AbstractionsAssembly, CoreAssembly);

        // CONTROL: the query resolves real types, so the comparison below is not two empty sets.
        actual.ShouldNotBeEmpty("the root namespace must expose the application surface");

        actual.ShouldBe(
            expected.Order(StringComparer.Ordinal).ToList(),
            "the application surface of MicroKit.Messaging is pinned by #185: an application " +
            "developer must meet these types and no others. Adding one is a deliberate act — " +
            "update this list and say why in the PR, and consider whether the type belongs in " +
            "MicroKit.Messaging.Spi instead. Do not delete the assertion.");
    }

    /// <summary>
    /// The SPI: what an author of a store, a transport or an integration package implements. Separate from the
    /// application surface so that neither can grow by accident into the other.
    /// </summary>
    [Fact]
    public void TheSpiSurface_MatchesTheSnapshot()
    {
        string[] expected =
        [
            // Transport and the wire form. MessageHeaders names the envelope's reserved
            // extensions (#186).
            "IMessageTransport", "MessageEnvelope", "MessageHeaders", "IEnvelopeReceiver",
            "EnvelopeReceiveResult", "ReceiveDisposition", "IMessageSerializer",
            // The seam a store provider calls to add a store to the engine (#188).
            "IMessageStoreSet", "MessageStoreBuilder", "MessageStoreRegistrationExtensions",
            // A partitioned store's instances (#191): the instance, its source and its scope's initializer.
            "MessageStoreInstance", "IMessageStoreInstanceSource", "IMessageStoreInstanceInitializer",
            // The local endpoint (#188 D7, D8): what an integration package sends local messages
            // through, the consumers it supplies, and its registration path.
            "ILocalMessageSender", "ILocalConsumerSource", "LocalConsumer", "MessagingIntegrationExtensions",
            // Stores, split by consumer (ISP).
            "IOutboxWriter", "IOutboxProcessorStore", "IOutboxAdminStore", "IOutboxRetentionStore",
            "IInboxGuardStore", "IInboxProcessorStore", "IInboxAdminStore", "IInboxRetentionStore",
            // What a store provider calls once its rows committed, to wake the store's outbox loop (#215).
            "IOutboxCommitSignal",
            // The rows and the types the stores exchange.
            "OutboxMessage", "InboxMessage", "OutboxClaim", "OutboxEndpoints", "MessageConsumerKey", "InboxClaim", "InboxClaimExclusions", "OutboxOutcome",
            "InboxOutcome", "InboxMessageKey", "InboxRowState",
            // Value objects carried on a row.
            "CorrelationId", "CausationId",
            // Row and outcome state.
            "OutboxMessageStatus", "InboxMessageStatus",
            "OutboxOutcomeKind", "InboxOutcomeKind",
            // The exceptions a provider raises across the seam, for the engine to classify.
            "OutboxPayloadException", "OutboxTransportUnavailableException",
            "OutboxConfigurationException", "InboxPayloadException", "InboxConfigurationException",
        ];

        var actual = VisibleTypeNamesIn("MicroKit.Messaging.Spi", AbstractionsAssembly, CoreAssembly);

        // CONTROL: the SPI namespace is populated, so a passing comparison means agreement.
        actual.ShouldNotBeEmpty("MicroKit.Messaging.Spi must expose the store and transport contracts");

        actual.ShouldBe(
            expected.Order(StringComparer.Ordinal).ToList(),
            "MicroKit.Messaging.Spi is the contract a store or transport author implements (#185). " +
            "It is public API: removing or renaming a member breaks every provider. Update this " +
            "list deliberately rather than deleting the assertion.");
    }

    /// <summary>
    /// Abstractions exposes the application surface and the SPI, and nothing in any third
    /// namespace.
    /// </summary>
    [Fact]
    public void Abstractions_ExposesNoOtherNamespace()
    {
        VisibleNamespacesIn(AbstractionsAssembly).ShouldBe(
            ["MicroKit.Messaging", "MicroKit.Messaging.Spi"],
            "the contracts package is the application surface plus the SPI (#185); a third public " +
            "namespace means one of the two grew a sub-namespace nobody decided on");
    }

    /// <summary>
    /// Core's public surface is composition only. <c>.Processing</c> and <c>.Registry</c> must stay
    /// absent: the processors, coordinators, batch results, metrics and registries all became
    /// internal with #185.
    /// </summary>
    [Fact]
    public void Core_ExposesCompositionOnly()
    {
        VisibleNamespacesIn(CoreAssembly).ShouldBe(
            ["MicroKit.Messaging", "MicroKit.Messaging.Options", "MicroKit.Messaging.Spi"],
            "Core publishes composition and options only (#185), plus one SPI registration seam " +
            "for store providers (#186). MicroKit.Messaging.Processing, MicroKit.Messaging.Registry " +
            "and, since #187, MicroKit.Messaging.Publishing must expose NOTHING — a name appearing " +
            "there means a processor, coordinator, batch result, metric, registry or contract " +
            "builder went public again");

        VisibleTypeNamesIn("MicroKit.Messaging.Options", CoreAssembly).ShouldBe(
            ["InboxProcessorOptions", "MessagingOptions", "OutboxProcessorOptions", "StoreInstanceOptions"]);
    }

    /// <summary>The two optional integration packages, pinned in full.</summary>
    [Fact]
    public void TheIntegrationPackages_MatchTheSnapshot()
    {
        VisibleNamespacesIn(EfCoreAssembly).ShouldBe(["MicroKit.Messaging.EntityFrameworkCore"]);
        VisibleTypeNamesIn("MicroKit.Messaging.EntityFrameworkCore", EfCoreAssembly).ShouldBe(
            [
                "EntityFrameworkOutbox",
                "EntityFrameworkOutboxBuilder",
                "InboxMessageConfiguration",
                "MessagingBuilderExtensions",
                "ModelBuilderExtensions",
                "OutboxMessageConfiguration",
            ],
            "the EF Core package exposes the two entity configurations, the store registration, its " +
            "builder and its key; the stores themselves are internal");

        VisibleNamespacesIn(MediatRGlueAssembly).ShouldBe(
            ["MicroKit.Messaging.MediatR.DependencyInjection"]);
        VisibleTypeNamesIn("MicroKit.Messaging.MediatR.DependencyInjection", MediatRGlueAssembly)
            .ShouldBe(
                ["MessagingMediatRExtensions"],
                "the glue is one registration method; the sink, the dispatch middleware and the " +
                "notification handler source are internal");
    }

    /// <summary>The conformance package (#135), pinned in full: the suites, their fixtures and their values.</summary>
    [Fact]
    public void TheTestingPackage_MatchesTheSnapshot()
    {
        var testing = typeof(MicroKit.Messaging.Testing.MessageStoreConformance).Assembly;
        VisibleNamespacesIn(testing).ShouldBe(["MicroKit.Messaging.Testing"]);
        VisibleTypeNamesIn("MicroKit.Messaging.Testing", testing).ShouldBe(
            [
                "BrokerObservation",
                "ConformanceCapability",
                "ConformanceException",
                "ConformanceResult",
                "ConformanceScenario`1",
                "ConformanceVariant",
                "IConformanceFixture",
                "IMessageStoreFixture",
                "IMessageStoreTestHost",
                "IMessageTransportFixture",
                "IMessageTransportTestHost",
                "MessageStoreConformance",
                "MessageStoreTestContext",
                "MessageTransportConformance",
                "MessageTransportTestContext",
                "MissingCapability",
                "StoreCapabilities",
                "TransportCapabilities",
            ],
            "the conformance package exposes the suites, the fixtures a provider implements and the values " +
            "they exchange; the scenarios' runs and the commit-signal recorder are internal");
    }

    /// <summary>
    /// The visible type names declared in <paramref name="ns"/> — compared by exact, ordinal
    /// namespace match.
    /// </summary>
    /// <remarks>
    /// Deliberately not NetArchTest's <c>ResideInNamespace</c>, which is a <b>prefix</b> match:
    /// asking it for <c>MicroKit.Messaging</c> also returns <c>MicroKit.Messaging.Spi</c>,
    /// <c>.Options</c> and <c>.Publishing</c>, so the application-surface snapshot would silently
    /// absorb every type in the module.
    /// </remarks>
    private static List<string> VisibleTypeNamesIn(string ns, params Assembly[] assemblies) =>
        assemblies
            .SelectMany(VisibleTypesOf)
            .Where(t => string.Equals(t.Namespace, ns, StringComparison.Ordinal))
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>The distinct namespaces in which <paramref name="assembly"/> exposes anything.</summary>
    private static List<string> VisibleNamespacesIn(Assembly assembly) =>
        VisibleTypesOf(assembly)
            .Select(t => t.Namespace ?? string.Empty)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Every type <paramref name="assembly"/> makes visible outside itself, as the runtime sees it.
    /// </summary>
    /// <remarks>
    /// <c>IsTrimmable</c> is set repo-wide, so the call raises IL2026, an error under Release. The
    /// suppression is sound rather than convenient: this is a test assembly, it is never published
    /// or trimmed, and the whole point of the method is to read a surface no trimmer has touched.
    /// Trimming the assemblies under test would be the one thing that could invalidate the
    /// snapshots, which is precisely what the diagnostic is warning about.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "AOT",
        "IL2026:RequiresUnreferencedCode",
        Justification = "Test-only assembly: never published, never trimmed. Reading the complete " +
                        "exported surface is the assertion.")]
    private static Type[] VisibleTypesOf(Assembly assembly) => assembly.GetExportedTypes();
}
