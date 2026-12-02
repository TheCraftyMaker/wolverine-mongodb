using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Wolverine.Configuration;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.MongoDB.Internals.Transport;

/// <summary>
/// Node control channel over the message store's own database: one <c>mongocontrol://&lt;node id&gt;</c>
/// endpoint per node, one document per control message in <c>wolverine_control_messages</c>.
/// Registered by <see cref="MongoDbMessageStore.Initialize"/> for Balanced hosts that configured no
/// other control endpoint.
/// </summary>
internal class MongoDbControlTransport : ITransport, IAsyncDisposable
{
    public const string ProtocolName = "mongocontrol";

    private readonly Cache<Guid, MongoDbControlEndpoint> _endpoints;
    private RetryBlock<List<Envelope>>? _deleteBlock;

    public MongoDbControlTransport(IMongoDatabase database, WolverineOptions options)
    {
        Options = options;
        Messages = database.GetCollection<ControlMessageDocument>(MongoConstants.ControlMessagesCollection);
        _endpoints = new Cache<Guid, MongoDbControlEndpoint>(nodeId => new MongoDbControlEndpoint(this, nodeId));
        ControlEndpoint = _endpoints[options.UniqueNodeId];
    }

    public WolverineOptions Options { get; }
    internal IMongoCollection<ControlMessageDocument> Messages { get; }
    public MongoDbControlEndpoint ControlEndpoint { get; }

    public string Protocol => ProtocolName;
    public string Name => "MongoDB control message transport for Wolverine node coordination";

    public Endpoint ReplyEndpoint() => ControlEndpoint;

    public Endpoint GetOrCreateEndpoint(Uri uri) => _endpoints[Guid.Parse(uri.Host)];

    public Endpoint? TryGetEndpoint(Uri uri)
        => Guid.TryParse(uri.Host, out var nodeId) && _endpoints.TryFind(nodeId, out var endpoint) ? endpoint : null;

    public IEnumerable<Endpoint> Endpoints() => _endpoints;

    public ValueTask InitializeAsync(IWolverineRuntime runtime)
    {
        foreach (var endpoint in Endpoints()) endpoint.Compile(runtime);

        _deleteBlock = new RetryBlock<List<Envelope>>(deleteAsync,
            runtime.LoggerFactory.CreateLogger<MongoDbControlTransport>(), runtime.Options.Durability.Cancellation);
        return ValueTask.CompletedTask;
    }

    public bool TryBuildBrokerUsage(out BrokerDescription description)
    {
        description = default!;
        return false;
    }

    public bool TryBuildStatefulResource(IWolverineRuntime runtime, out IStatefulResource? resource)
    {
        resource = default;
        return false;
    }

    public Task DeleteEnvelopesAsync(List<Envelope> envelopes)
        => _deleteBlock?.PostAsync(envelopes)
           ?? throw new InvalidOperationException("The MongoDbControlTransport has not been initialized");

    private Task deleteAsync(List<Envelope> envelopes, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested || envelopes.Count == 0) return Task.CompletedTask;

        var ids = envelopes.Select(x => x.Id);
        return Messages.DeleteManyAsync(Builders<ControlMessageDocument>.Filter.In(x => x.Id, ids), cancellation);
    }

    public async ValueTask DisposeAsync()
    {
        if (_deleteBlock == null) return;

        try
        {
            await _deleteBlock.DrainAsync();
        }
        catch (TaskCanceledException)
        {
            // Shutting down: the drain was cancelled, and the delete block is disposed below.
        }

        _deleteBlock.SafeDispose();
    }
}
