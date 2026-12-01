using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;

namespace Wolverine.MongoDB;

public static class WolverineMongoDbExtensions
{
    /// <summary>
    /// Use MongoDB for Wolverine's transactional inbox/outbox message storage.
    /// Requires an <see cref="IMongoClient"/> to be registered in the application's
    /// container. The MongoDB server must be running as a replica set so that
    /// multi-document transactions are available.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Domain-write atomicity contract.</b> The "domain write + outbox write in one
    /// transaction" guarantee only holds when the handler enlists its own MongoDB writes in
    /// the Wolverine-managed transaction. Wolverine opens an <see cref="IClientSessionHandle"/>
    /// for the handler and persists outgoing/inbox envelopes on that session; for a domain
    /// write to commit atomically with those envelopes, every write must run on that session.
    /// </para>
    /// <para>
    /// The recommended handler write surface is <see cref="MongoDbUnitOfWork"/>: accept it as a
    /// handler parameter and the generated frame threads the active
    /// <see cref="IClientSessionHandle"/> into every write performed through
    /// <see cref="MongoDbUnitOfWork.Collection{T}"/>, making it impossible to forget the session.
    /// The raw <see cref="IClientSessionHandle"/> parameter pattern remains valid for
    /// repository-based handlers: accept the generated session and pass it to every MongoDB
    /// write you perform (for example <c>collection.InsertOneAsync(session, doc)</c>).
    /// </para>
    /// <para>
    /// The <see cref="IMongoDatabase"/> registered by this method does NOT auto-enlist in the
    /// transaction. A handler that resolves the database (or a collection) and writes WITHOUT
    /// the session writes outside the transaction, so its domain write is NOT atomic with the
    /// outbox and can be lost or duplicated on failure.
    /// </para>
    /// </remarks>
    /// <param name="options"></param>
    /// <param name="databaseName">The MongoDB database name to use</param>
    /// <param name="configure">Optional callback to tune MongoDB-specific persistence options such as lock lease duration</param>
    /// <returns></returns>
    public static WolverineOptions UseMongoDbPersistence(this WolverineOptions options, string databaseName,
        Action<MongoDbPersistenceOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        // One call per host: a second call would register a second message store and database, and the
        // outbox and the generated handlers would silently end up in different databases.
        if (options.Services.Any(x => x.ServiceType == typeof(PersistenceRegistered)))
        {
            throw new InvalidOperationException(
                $"UseMongoDbPersistence was already called on this host; it cannot be called again with database '{databaseName}'. " +
                "Wolverine.MongoDB persists to exactly one database per host.");
        }

        options.Services.AddSingleton<PersistenceRegistered>();

        var persistenceOptions = new MongoDbPersistenceOptions();
        configure?.Invoke(persistenceOptions);

        // Publish the explicit per-type collection mappings to the naming resolver before anything can
        // resolve a collection for this database, then register the policy that claims a collection for
        // every saga/entity type this provider will persist. The policy runs inside HandlerGraph.Compile
        // — before any listener starts, and in TypeLoadMode.Static too — so a collection-name collision
        // fails the deploy instead of silently mixing two types' documents. See MongoCollectionNaming.
        MongoCollectionNaming.ApplyMappings(databaseName, persistenceOptions.CollectionMappings);
        options.Policies.Add(new MongoDbCollectionNamePolicy(databaseName));

        options.Services.AddSingleton<IMessageStore>(sp =>
        {
            var client = sp.GetRequiredService<IMongoClient>();
            var wolverineOptions = sp.GetRequiredService<WolverineOptions>();
            return new MongoDbMessageStore(client, databaseName, wolverineOptions, persistenceOptions);
        });

        // Register the MongoDB database for use by code-generated handlers
        options.Services.AddSingleton(sp =>
            sp.GetRequiredService<IMongoClient>().GetDatabase(databaseName));

        options.CodeGeneration.InsertFirstPersistenceStrategy<MongoDbPersistenceFrameProvider>();
        options.CodeGeneration.ReferenceAssembly(typeof(WolverineMongoDbExtensions).Assembly);

        // CritterWatch / saga-explorer diagnostic surface — MongoDB owns every saga whose state is
        // stored in this database (matches RavenDb; above Cosmos, which does not register it). The
        // runtime aggregator fans out across all registered ISagaStoreDiagnostics, so this lives
        // next to the Marten / EF Core / RavenDb ones for hosts that mix saga storages. Mirrors
        // WolverineRavenDbExtensions.cs:33-36. The impl takes IMongoClient (not the DI-registered
        // IMongoDatabase) so it acquires the database handle itself, and databaseName is closed over
        // from this method's parameter — the same name every collection in the store uses.
        options.Services.AddSingleton<ISagaStoreDiagnostics>(sp =>
            new MongoDbSagaStoreDiagnostics(
                sp.GetRequiredService<Wolverine.Runtime.IWolverineRuntime>(),
                sp.GetRequiredService<IMongoClient>(),
                databaseName));

        return options;
    }

    /// <summary>Marks a host that already called <see cref="UseMongoDbPersistence"/>.</summary>
    private sealed class PersistenceRegistered;
}
