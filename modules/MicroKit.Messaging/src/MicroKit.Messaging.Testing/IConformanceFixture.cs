namespace MicroKit.Messaging.Testing;

/// <summary>
/// What every conformance fixture declares: the variants the suite runs each scenario under, and the
/// capabilities the provider lacks.
/// </summary>
/// <remarks>
/// A provider implements a suite's fixture — <see cref="IMessageStoreFixture"/> or
/// <see cref="IMessageTransportFixture"/> — never this interface alone.
/// </remarks>
public interface IConformanceFixture
{
    /// <summary>
    /// The configurations of the provider the suite runs every scenario under: at least one. A variant is
    /// a name the fixture interprets when it builds a host — a database, a client setting, a context
    /// option the host is free to choose.
    /// </summary>
    IReadOnlyList<ConformanceVariant> Variants { get; }

    /// <summary>
    /// The capabilities this provider lacks, each with its reason. A scenario that needs one reports
    /// <see cref="ConformanceResult.NotApplicable"/>, never a pass. Empty when nothing is missing.
    /// </summary>
    IReadOnlyList<MissingCapability> MissingCapabilities { get; }
}
