using System.Runtime.CompilerServices;

namespace MicroKit.Messaging.ArchitectureTests;

/// <summary>
/// The conformance package stays framework-neutral, and the suites run on the public API alone (#135 D10).
/// </summary>
public sealed class TestingPackageArchitectureTests
{
    private static readonly Assembly TestingAssembly = typeof(MicroKit.Messaging.Testing.MessageStoreConformance).Assembly;

    private static readonly string[] Allowed =
    [
        "MicroKit.Messaging.Abstractions",
        "MicroKit.Messaging",
        "Microsoft.Extensions.DependencyInjection.Abstractions",
        "Microsoft.Extensions.Logging.Abstractions",
        "Microsoft.Extensions.TimeProvider.Testing",
    ];

    /// <summary>
    /// What a provider takes into its own test project is its own choice: the package brings no test
    /// framework, no assertion library, no mocking library and no EF Core with it.
    /// </summary>
    [Fact]
    public void Testing_ReferencesOnlyTheModuleTheDIAndLoggingAbstractionsAndTheFakeClock()
    {
        var referenced = ReferencesOf(TestingAssembly);

        // Control: the query sees the package's references at all.
        referenced.ShouldContain("MicroKit.Messaging.Abstractions");

        var unexpected = referenced
            .Where(static name => name is not "netstandard" && !name.StartsWith("System", StringComparison.Ordinal))
            .Where(static name => !Allowed.Contains(name, StringComparer.Ordinal))
            .ToList();
        unexpected.ShouldBeEmpty(
            "MicroKit.Messaging.Testing references the module, the DI and logging abstractions and the fake " +
            "clock only: no xunit*, NUnit*, MSTest*, Shouldly, NSubstitute or Microsoft.EntityFrameworkCore*");
    }

    /// <summary>
    /// The same rule on what the package declares, which is what a consumer restores: a reference no code uses
    /// leaves no trace in the assembly, and still ships as a NuGet dependency.
    /// </summary>
    [Fact]
    public void Testing_DeclaresOnlyTheModuleTheDIAndLoggingAbstractionsAndTheFakeClock()
    {
        var project = System.Xml.Linq.XDocument.Load(TestingProjectFile());
        var packages = project.Descendants("PackageReference").Select(static e => (string)e.Attribute("Include")!).Order(StringComparer.Ordinal).ToList();
        var projects = project.Descendants("ProjectReference").Select(static e => Path.GetFileNameWithoutExtension((string)e.Attribute("Include")!)).Order(StringComparer.Ordinal).ToList();

        packages.ShouldBe(["Microsoft.Extensions.DependencyInjection.Abstractions", "Microsoft.Extensions.Logging.Abstractions", "Microsoft.Extensions.TimeProvider.Testing"]);
        projects.ShouldBe(["MicroKit.Messaging", "MicroKit.Messaging.Abstractions"]);
    }

    /// <summary>
    /// The suites prove what a provider can do with the public API: no module assembly opens its internals to
    /// the package, nor to the project that runs the EF store through the store conformance.
    /// </summary>
    [Fact]
    public void NoModuleAssembly_GrantsInternalsToTheTestingPackageOrTheConformanceRun()
    {
        Assembly[] module =
        [
            typeof(IIntegrationEvent).Assembly,
            typeof(MessagingBuilder).Assembly,
            typeof(ModelBuilderExtensions).Assembly,
            typeof(MessagingMediatRExtensions).Assembly,
            TestingAssembly,
        ];
        var grants = module
            .SelectMany(static a => a.GetCustomAttributes<InternalsVisibleToAttribute>()
                .Select(g => (Assembly: a.GetName().Name, Grantee: g.AssemblyName.Split(',')[0].Trim())))
            .ToList();

        // Control: the query reads the grants the module does make.
        grants.ShouldContain(("MicroKit.Messaging", "MicroKit.Messaging.UnitTests"));

        grants.Where(static g => g.Grantee is "MicroKit.Messaging.Testing" or "MicroKit.Messaging.IntegrationTests.Conformance")
            .ShouldBeEmpty("the conformance suites and the EF store's conformance run use the public API alone");
    }

    private static string TestingProjectFile()
    {
        const string relative = "src/MicroKit.Messaging.Testing/MicroKit.Messaging.Testing.csproj";
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relative);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException($"{relative} is not above {AppContext.BaseDirectory}.");
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "AOT",
        "IL2026:RequiresUnreferencedCode",
        Justification = "Test-only assembly: never published, never trimmed. Reading the untrimmed references is the assertion.")]
    private static List<string> ReferencesOf(Assembly assembly)
        => [.. assembly.GetReferencedAssemblies().Select(static a => a.Name!)];
}
