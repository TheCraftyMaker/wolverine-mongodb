using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using JasperFx;
using Microsoft.Extensions.Logging;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Wolverine.Configuration.Capabilities;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.MongoDB.Internals;

/// <summary>
/// MongoDB-backed implementation of <see cref="ISagaStoreDiagnostics"/>. Walks the Wolverine
/// handler graph for every saga chain the <see cref="MongoDbPersistenceFrameProvider"/> owns, then
/// routes <c>ReadSaga</c> / <c>ListSagaInstances</c> calls through the configured
/// database so monitoring tools (CritterWatch in particular) can surface saga state JSON without
/// reaching into MongoDB directly. Mirrors <c>RavenDbSagaStoreDiagnostics</c>; MongoDB stores each
/// saga type in its own <c>wolverine_saga_&lt;type&gt;</c> collection with a native <c>_id</c>
/// (Guid/string/int/long). Per the <see cref="ISagaStoreDiagnostics"/> contract, the caller-supplied
/// identity is coerced to the saga's native id type before querying (e.g. a <c>string</c> handed in
/// for a <c>Guid</c>-keyed saga is parsed) — mirrors <c>MartenSagaStoreDiagnostics.coerceIdentity</c>.
/// </summary>
/// <remarks>
/// <para>Wolverine's runtime aggregator (<c>AggregateSagaStoreDiagnostics</c>) fans out across every
/// registered <see cref="ISagaStoreDiagnostics"/>, so this participates alongside Marten / EF Core /
/// RavenDb when a host wires more than one saga storage. Registered in
/// <see cref="WolverineMongoDbExtensions.UseMongoDbPersistence"/>.</para>
///
/// <para><b>Reflective bridge over Wolverine internals.</b> Every in-repo saga-diagnostics provider
/// (RavenDb / Marten / EF Core / RDBMS) reaches three Wolverine core members directly —
/// <c>WolverineOptions.HandlerGraph</c>, <c>HandlerGraph.Container</c>, and
/// <c>SagaDescriptorBuilder.Build</c> — because each of those packages is on Wolverine's
/// <c>[InternalsVisibleTo]</c> list. All three members are <c>internal</c>. This package ships
/// OUTSIDE the Wolverine repo (it references the WolverineFx NuGet package), so it reaches the SAME
/// members reflectively. The reflection is isolated in the three <c>Resolve*</c> methods below and is
/// resolved once, non-throwing (a null accessor never breaks DI registration or host startup — the
/// null case is only surfaced if a diagnostic method is actually invoked). <b>TODO(upstream):</b> if
/// this provider is contributed into the Wolverine repo (and added to Wolverine's
/// <c>[InternalsVisibleTo]</c> alongside RavenDb), delete the <c>Resolve*</c> reflection and replace
/// each call site with the direct member access every sibling provider uses.</para>
/// </remarks>
internal sealed class MongoDbSagaStoreDiagnostics : ISagaStoreDiagnostics
{
    private readonly IWolverineRuntime _runtime;
    private readonly IMongoClient _client;
    private readonly string _databaseName;
    private readonly object _gate = new();
    private Dictionary<string, Type>? _sagaIndex;

    // Reflective bridges over Wolverine core internals — see class remarks / TODO(upstream). Resolved
    // once, null on miss (never throwing) so type initialisation and host startup stay safe.
    private static readonly PropertyInfo? _handlerGraphAccessor = resolveHandlerGraphAccessor();
    private static readonly PropertyInfo? _containerAccessor = resolveContainerAccessor();
    private static readonly MethodInfo? _buildDescriptor = resolveBuildDescriptor();

    public MongoDbSagaStoreDiagnostics(IWolverineRuntime runtime, IMongoClient client, string databaseName)
    {
        _runtime = runtime;
        _client = client;
        _databaseName = databaseName;
    }

    public Task<IReadOnlyList<SagaDescriptor>> GetRegisteredSagasAsync(CancellationToken ct)
    {
        var distinct = sagaIndex().Values.Distinct().ToArray();
        var descriptors = distinct.Select(buildDescriptor).ToArray();
        return Task.FromResult<IReadOnlyList<SagaDescriptor>>(descriptors);
    }

    // A private generic helper readSagaAsync<TSaga, TId> is invoked reflectively because both the
    // saga type and its native id type are only known at runtime; MongoDB needs the closed
    // IMongoCollection<TSaga> to deserialize the saga POCO, and the filter value must be statically
    // typed as TId (not `object`) so the driver resolves "_id" through TSaga's class map — the same
    // GuidSerializer/[BsonGuidRepresentation] the id member carries — instead of falling back to
    // ObjectSerializer, which cannot serialize an unrepresented Guid. Same MakeGenericMethod pattern
    // the provider uses for DetermineStorageActionFrame.
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "Generic readSagaAsync<TSaga, TId> invoked reflectively; saga types statically rooted via handler discovery. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "MakeGenericMethod over the runtime saga/id types; saga types statically rooted via handler discovery. See AOT guide.")]
    public async Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, CancellationToken ct)
    {
        if (!sagaIndex().TryGetValue(sagaTypeName, out var sagaType)) return null;
        if (identity is null) return null;

        // Before the first saga message, the saga frames have not aligned the class map yet. Looking it up
        // first would auto-map and freeze it without Wolverine's identity member.
        MongoIdentityMapping.EnsureIdMember(sagaType);
        var idMemberMap = BsonClassMap.LookupClassMap(sagaType).IdMemberMap;
        if (idMemberMap is null) return null;

        // The ISagaStoreDiagnostics contract expects the implementation to coerce as needed (a
        // caller may hand a string for a Guid/int/long-keyed saga — e.g. a URL-rehydrated id).
        var coerced = coerceIdentity(identity, idMemberMap.MemberType);
        if (coerced is null) return null;

        var helper = typeof(MongoDbSagaStoreDiagnostics)
            .GetMethod(nameof(readSagaAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType, coerced.GetType());

        var task = (Task<SagaInstanceState?>)helper.Invoke(this, [coerced, ct])!;
        return await task;
    }

    private async Task<SagaInstanceState?> readSagaAsync<TSaga, TId>(TId identity, CancellationToken ct)
        where TSaga : class
    {
        var collection = _client.GetDatabase(_databaseName)
            .GetCollection<TSaga>(MongoCollectionNaming.ResolveSaga(_databaseName, typeof(TSaga)));

        var saga = await collection
            .Find(Builders<TSaga>.Filter.Eq(MongoConstants.IdElement, identity))
            .FirstOrDefaultAsync(ct);

        if (saga is null) return null;
        return buildInstance(typeof(TSaga), identity!, saga);
    }

    // Mirrors MartenSagaStoreDiagnostics.coerceIdentity: pass-through when the caller already handed
    // us the saga's native id type; parse a string into Guid/int/long when the native type demands
    // it (the common case — a diagnostics caller rehydrating an id from a URL or JSON payload never
    // has the original CLR type). Unparseable/unconvertible input returns null, which routes upstream
    // as "saga not found" — the right behavior for a mistyped id, and never a throw.
    private static object? coerceIdentity(object identity, Type idType)
    {
        var sourceType = identity.GetType();
        if (sourceType == idType) return identity;

        try
        {
            if (idType == typeof(Guid) && identity is string s) return Guid.Parse(s);
            if (idType == typeof(int) && identity is string si) return int.Parse(si);
            if (idType == typeof(long) && identity is string sl) return long.Parse(sl);
            return Convert.ChangeType(identity, idType);
        }
        catch
        {
            return null;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "Generic querySagasAsync<TSaga> invoked reflectively; saga types statically rooted via handler discovery. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "MakeGenericMethod over the runtime saga type; saga types statically rooted via handler discovery. See AOT guide.")]
    public async Task<IReadOnlyList<SagaInstanceState>> ListSagaInstancesAsync(string sagaTypeName, int count, CancellationToken ct)
    {
        if (!sagaIndex().TryGetValue(sagaTypeName, out var sagaType))
            return Array.Empty<SagaInstanceState>();

        var clamped = Math.Clamp(count, 0, 1000);
        if (clamped == 0) return Array.Empty<SagaInstanceState>();

        MongoIdentityMapping.EnsureIdMember(sagaType);

        var helper = typeof(MongoDbSagaStoreDiagnostics)
            .GetMethod(nameof(querySagasAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType);

        var task = (Task<IReadOnlyList<SagaInstanceState>>)helper.Invoke(this, [clamped, ct])!;
        return await task;
    }

    private async Task<IReadOnlyList<SagaInstanceState>> querySagasAsync<TSaga>(int count, CancellationToken ct)
        where TSaga : class
    {
        var sagaType = typeof(TSaga);
        var collection = _client.GetDatabase(_databaseName)
            .GetCollection<TSaga>(MongoCollectionNaming.ResolveSaga(_databaseName, sagaType));

        var sagas = await collection
            .Find(FilterDefinition<TSaga>.Empty)
            .Limit(count)
            .ToListAsync(ct);

        var list = new List<SagaInstanceState>(sagas.Count);
        foreach (var saga in sagas)
        {
            // Identity extraction via the driver class map — the same idiomatic mechanism
            // MongoEntityOperations.idOf uses for entity frames (honours the default Id convention,
            // works for every native id type with no per-type code).
            var id = BsonClassMap.LookupClassMap(sagaType).IdMemberMap?.Getter(saga) ?? string.Empty;
            list.Add(buildInstance(sagaType, id, saga));
        }

        return list;
    }

    // Mirrors RavenDb/Marten/EF Core/RDBMS, all of which call the internal SagaDescriptorBuilder.Build
    // directly. See class remarks / TODO(upstream) — upstream this whole body becomes the one-liner
    // every sibling provider uses:
    //     return SagaDescriptorBuilder.Build(_runtime.Options.HandlerGraph, sagaType, "MongoDb");
    private SagaDescriptor buildDescriptor(Type sagaType)
    {
        if (_buildDescriptor is null)
        {
            throw new InvalidOperationException(
                "Could not resolve Wolverine's internal SagaDescriptorBuilder.Build(HandlerGraph, Type, string?). " +
                "This indicates an incompatible WolverineFx version — keep the external/wolverine submodule pinned " +
                "in sync with the WolverineFx package version in Directory.Packages.props.");
        }

        return (SagaDescriptor)_buildDescriptor.Invoke(null, [handlerGraph(), sagaType, "MongoDb"])!;
    }

    // JsonSerializer.SerializeToElement(saga, sagaType) over a runtime-resolved saga type — identical
    // to RavenDbSagaStoreDiagnostics.buildInstance. IsCompleted reads the base Saga flag.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Reflection-based STJ over runtime saga type; AOT consumers supply a JsonSerializerContext for their saga types. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Reflection-based STJ over runtime saga type; AOT consumers supply a JsonSerializerContext for their saga types. See AOT guide.")]
    private static SagaInstanceState buildInstance(Type sagaType, object identity, object saga)
    {
        var stateJson = JsonSerializer.SerializeToElement(saga, sagaType);
        var isCompleted = saga is global::Wolverine.Saga sagaBase && sagaBase.IsCompleted();
        return new SagaInstanceState(
            sagaType.FullNameInCode(),
            identity,
            isCompleted,
            stateJson,
            null);
    }

    // Locates the saga types whose chain this provider owns, indexed by both FullName (canonical) and Name
    // (short, caller-friendly) so the aggregator routes on either form. Double-checked lock; built once on
    // first diagnostic call.
    private Dictionary<string, Type> sagaIndex()
    {
        if (_sagaIndex is not null) return _sagaIndex;
        lock (_gate)
        {
            if (_sagaIndex is not null) return _sagaIndex;

            var index = new Dictionary<string, Type>(StringComparer.Ordinal);
            var rules = _runtime.Options.CodeGeneration;
            if (!rules.PersistenceProviders().OfType<MongoDbPersistenceFrameProvider>().Any())
            {
                _sagaIndex = index;
                return index;
            }

            var graph = handlerGraph();
            var container = readContainer(graph);

            // Chains holds only the root chain of each message type. Under MultipleHandlerBehavior.Separated, a
            // message that several saga types handle gets one saga chain per saga type in the root's ByEndpoint.
            foreach (var chain in graph.Chains.SelectMany(c => c.ByEndpoint.Prepend(c)).OfType<SagaChain>())
            {
                // CanPersist answers true for every type (IsCatchAll), so it cannot tell a MongoDB saga from
                // one a selective provider owns. Ask the question SagaChain asks when it generates the saga
                // frames, as MongoDbCollectionNamePolicy does.
                bool owned;
                try
                {
                    owned = rules.GetPersistenceProviders(chain, container!) is MongoDbPersistenceFrameProvider;
                }
                catch (Exception e)
                {
                    // One chain the provider rules cannot answer for must not hide the other sagas, but the
                    // omission must be visible.
                    _runtime.LoggerFactory.CreateLogger<MongoDbSagaStoreDiagnostics>().LogWarning(e,
                        "Could not determine the persistence provider of saga {SagaType}; leaving it out of the "
                        + "MongoDB saga diagnostics", chain.SagaType.FullName);
                    owned = false;
                }

                if (!owned) continue;
                index.TryAdd(chain.SagaType.FullName!, chain.SagaType);
                index.TryAdd(chain.SagaType.Name, chain.SagaType);
            }

            _sagaIndex = index;
            return index;
        }
    }

    // Reflective accessor for the internal WolverineOptions.HandlerGraph instance (see class remarks).
    private HandlerGraph handlerGraph()
    {
        if (_handlerGraphAccessor?.GetValue(_runtime.Options) is HandlerGraph graph)
        {
            return graph;
        }

        throw new InvalidOperationException(
            "Could not resolve Wolverine's internal WolverineOptions.HandlerGraph. This indicates an " +
            "incompatible WolverineFx version — keep the external/wolverine submodule pinned in sync with " +
            "the WolverineFx package version in Directory.Packages.props.");
    }

    // Reflective accessor for the internal HandlerGraph.Container (an IServiceContainer). May be null if
    // reflection fails; sagaIndex then skips any chain whose ownership check cannot run without it.
    private static IServiceContainer? readContainer(HandlerGraph graph)
        => _containerAccessor?.GetValue(graph) as IServiceContainer;

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "GetProperty on the well-known public WolverineOptions type; the internal HandlerGraph accessor is present by construction. See AOT guide.")]
    private static PropertyInfo? resolveHandlerGraphAccessor()
        => typeof(WolverineOptions).GetProperty("HandlerGraph",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "GetProperty on the well-known public HandlerGraph type; the internal Container accessor is present by construction. See AOT guide.")]
    private static PropertyInfo? resolveContainerAccessor()
        => typeof(HandlerGraph).GetProperty("Container",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    // typeof(SagaChain).Assembly is the Wolverine core assembly (same one that owns SagaDescriptorBuilder).
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Resolving an internal core helper by name during diagnostics; core saga types are statically rooted via handler discovery. See AOT guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2057",
        Justification = "Assembly.GetType over a constant, in-assembly core type name present in the referenced WolverineFx assembly by construction. See AOT guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "GetMethod on the resolved internal SagaDescriptorBuilder type; the method is present by construction. See AOT guide.")]
    private static MethodInfo? resolveBuildDescriptor()
        => typeof(SagaChain).Assembly
            .GetType("Wolverine.Persistence.Sagas.SagaDescriptorBuilder")
            ?.GetMethod("Build", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
}
