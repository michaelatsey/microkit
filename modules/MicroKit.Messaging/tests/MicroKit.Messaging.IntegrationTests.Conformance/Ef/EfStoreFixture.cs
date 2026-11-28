using Microsoft.Extensions.Primitives;

namespace MicroKit.Messaging.IntegrationTests.Conformance.Ef;

/// <summary>
/// The EF Core store's conformance fixture: a clean host per scenario over a database of its own, the store
/// registered as an application registers it (<c>UseEntityFrameworkOutbox&lt;TContext&gt;()</c>), never started.
/// </summary>
public abstract class EfStoreFixture : IMessageStoreFixture
{
    public abstract IReadOnlyList<ConformanceVariant> Variants { get; }

    public abstract IReadOnlyList<MissingCapability> MissingCapabilities { get; }

    /// <summary>Applied after the store is registered: the faulty doubles decorate its keyed services here.</summary>
    public Action<IServiceCollection, MessageStoreKey>? Decorate { get; init; }

    public ConformanceVariant Variant(string name) => Variants.Single(v => v.Name == name);

    public async ValueTask<IMessageStoreTestHost> CreateHostAsync(MessageStoreTestContext context, CancellationToken ct = default)
    {
        var databases = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            return await BuildAsync(context, databases, ct);
        }
        catch
        {
            // Nothing outlives a host that could not be built: the databases created so far are dropped, each on
            // its own, and the build's own fault is the one reported.
            foreach (var connectionString in databases.Values)
            {
                try
                {
                    await DropDatabaseAsync(connectionString);
                }
#pragma warning disable CA1031 // a failed drop must not hide the build's fault
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }

            throw;
        }
    }

    private async Task<IMessageStoreTestHost> BuildAsync(MessageStoreTestContext context, Dictionary<string, string> databases, CancellationToken ct)
    {
        if (context.Instances.Count == 0)
        {
            databases[string.Empty] = await CreateDatabaseAsync(ct);
        }
        else
        {
            foreach (var instance in context.Instances)
            {
                databases[instance.Id] = await CreateDatabaseAsync(ct);
            }
        }

        var variant = context.Variant;
        var services = new ServiceCollection();
        services.AddLogging();
        context.AddSuiteServices(services);
        var partitioned = context.Instances.Count > 0;
        if (partitioned)
        {
            services.AddSingleton(new FixtureInstances(context.Instances, databases));
            services.AddScoped<InstanceConnection>();
            services.AddDbContext<ConformanceDbContext>((sp, o) => Configure(o, sp.GetRequiredService<InstanceConnection>().Required, variant));
        }
        else
        {
            services.AddDbContext<ConformanceDbContext>(o => Configure(o, databases[string.Empty], variant));
        }

        services.AddMicroKitMessaging(bus =>
        {
            bus.ServiceName = "microkit.conformance";
            bus.UseEntityFrameworkOutbox<ConformanceDbContext>(store =>
            {
                if (partitioned)
                {
                    store.PartitionedBy<FixtureInstanceSource, FixtureInstanceInitializer>();
                }
            });
        });

        var key = EntityFrameworkOutbox.KeyOf<ConformanceDbContext>();
        Decorate?.Invoke(services, key);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        return new EfStoreTestHost(this, provider, key, databases);
    }

    protected internal abstract Task<string> CreateDatabaseAsync(CancellationToken ct);

    protected internal abstract Task DropDatabaseAsync(string connectionString);

    /// <summary>The context options of <paramref name="variant"/>: the configuration a host is free to choose.</summary>
    protected internal abstract void Configure(DbContextOptionsBuilder options, string connectionString, ConformanceVariant variant);

    /// <summary>The context options the rows are read back with, outside the suite's scopes.</summary>
    protected internal abstract void ConfigureReader(DbContextOptionsBuilder options, string connectionString);
}

/// <summary>One scenario's host: the root provider over the scenario's databases.</summary>
internal sealed class EfStoreTestHost(
    EfStoreFixture fixture, ServiceProvider provider, MessageStoreKey store, Dictionary<string, string> databases)
    : IMessageStoreTestHost
{
    public IServiceProvider Services => provider;

    public MessageStoreKey Store => store;

    public async ValueTask CommitAsync(IServiceProvider scope, CancellationToken ct = default)
        => await scope.GetRequiredService<ConformanceDbContext>().SaveChangesAsync(ct);

    public async ValueTask<IReadOnlyList<OutboxMessage>> ReadOutboxAsync(MessageStoreInstance? instance = null, CancellationToken ct = default)
    {
        await using var context = Reader(instance);
        return await context.OutboxMessages.AsNoTracking().ToListAsync(ct);
    }

    public async ValueTask<IReadOnlyList<InboxMessage>> ReadInboxAsync(MessageStoreInstance? instance = null, CancellationToken ct = default)
    {
        await using var context = Reader(instance);
        return await context.InboxMessages.AsNoTracking().ToListAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        // Every database is dropped, whatever the provider's disposal or another drop throws; the first fault is
        // rethrown once all have been tried.
        var faults = new List<Exception>();
        try
        {
            await provider.DisposeAsync();
        }
        catch (Exception ex)
        {
            faults.Add(ex);
        }

        foreach (var connectionString in databases.Values)
        {
            try
            {
                await fixture.DropDatabaseAsync(connectionString);
            }
            catch (Exception ex)
            {
                faults.Add(ex);
            }
        }

        if (faults.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(faults[0]).Throw();
        }
    }

    private ConformanceDbContext Reader(MessageStoreInstance? instance)
    {
        var options = new DbContextOptionsBuilder<ConformanceDbContext>();
        fixture.ConfigureReader(options, databases[instance?.Id ?? string.Empty]);
        return new ConformanceDbContext(options.Options);
    }
}

/// <summary>The scenario's instances and the database of each.</summary>
internal sealed class FixtureInstances(IReadOnlyList<MessageStoreInstance> instances, Dictionary<string, string> databases)
{
    public IReadOnlyList<MessageStoreInstance> Instances => instances;

    public string ConnectionStringOf(MessageStoreInstance instance) => databases[instance.Id];
}

/// <summary>The scope's instance connection, set by the initializer before the context is built.</summary>
internal sealed class InstanceConnection
{
    public string? Current { get; set; }

    public string Required => Current
        ?? throw new InvalidOperationException("The context was built before the instance initializer ran in this scope.");
}

internal sealed class FixtureInstanceSource(FixtureInstances instances) : IMessageStoreInstanceSource
{
    public IReadOnlyCollection<MessageStoreInstance> GetInstances() => [.. instances.Instances];

    public IChangeToken GetChangeToken() => new CancellationChangeToken(CancellationToken.None);

    public bool TryGetInstance(MessageContext context, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out MessageStoreInstance? instance)
    {
        instance = instances.Instances.FirstOrDefault(i => i.Id == context.TenantId);
        return instance is not null;
    }
}

internal sealed class FixtureInstanceInitializer(FixtureInstances instances, InstanceConnection connection) : IMessageStoreInstanceInitializer
{
    public ValueTask InitializeAsync(MessageStoreInstance instance, IServiceProvider services, CancellationToken ct = default)
    {
        connection.Current = instances.ConnectionStringOf(instance);
        return ValueTask.CompletedTask;
    }
}
