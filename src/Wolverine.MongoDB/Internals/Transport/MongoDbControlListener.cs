using JasperFx.Core;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.MongoDB.Internals.Transport;

internal class MongoDbControlListener : IListener
{
    private static TimeSpan StopTimeout => MongoDbDurabilityAgent.StopTimeout;

    private readonly CancellationTokenSource _cancellation;
    private readonly IReceiver _receiver;
    private readonly MongoDbControlTransport _transport;
    private readonly ILogger<MongoDbControlListener> _logger;
    private readonly Task _receivingLoop;
    private int _disposed;

    public MongoDbControlListener(MongoDbControlTransport transport, MongoDbControlEndpoint endpoint,
        IReceiver receiver, ILogger<MongoDbControlListener> logger, CancellationToken cancellation)
    {
        _transport = transport;
        _receiver = receiver;
        _logger = logger;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Address = endpoint.Uri;

        // The loop reads this copy, never _cancellation itself: DisposeAsync disposes _cancellation once its
        // bounded wait ends, and a loop still running past that wait would throw ObjectDisposedException on
        // _cancellation.Token. A token stays readable after its source is disposed.
        var token = _cancellation.Token;

        _receivingLoop = Task.Run(async () =>
        {
            // Spread the first poll so two nodes started together do not hit the collection in lockstep.
            await Task.Delay(Random.Shared.Next(100, 1000).Milliseconds(), token);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await pollAsync(token);
                }
                catch (OperationCanceledException)
                {
                    // Shutting down.
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error polling the MongoDB control queue for node {NodeId}",
                        transport.Options.UniqueNodeId);
                }

                await Task.Delay(1.Seconds(), token);
            }
        }, token);
    }

    public Uri Address { get; }
    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    // The poll deletes each batch after the receiver has taken it (see pollAsync), so acknowledging one
    // envelope has nothing left to delete.
    public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;

    public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;

    public async ValueTask StopAsync()
    {
        if (Volatile.Read(ref _disposed) == 0) await _cancellation.CancelAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        await _cancellation.CancelAsync();
        try
        {
            await _receivingLoop.WaitAsync(StopTimeout);
        }
        catch (OperationCanceledException)
        {
            // Expected: the loop awaits Task.Delay on the cancelled token, so it ends in the Canceled state.
        }
        catch (TimeoutException)
        {
            // The loop reads only its copied token, so disposing the source below is still safe.
            _logger.LogWarning(
                "The MongoDB control queue poll for node {NodeId} did not observe cancellation within {Timeout}; " +
                "continuing disposal.", _transport.Options.UniqueNodeId, StopTimeout);
        }

        _cancellation.Dispose();
    }

    private async Task pollAsync(CancellationToken token)
    {
        // The expiry predicate closes the window between a message's expiry and the TTL monitor's
        // next sweep (up to a minute), so a stale agent command is never delivered late.
        var filter = Builders<ControlMessageDocument>.Filter.And(
            Builders<ControlMessageDocument>.Filter.Eq(x => x.NodeId, _transport.Options.UniqueNodeId),
            Builders<ControlMessageDocument>.Filter.Gt(x => x.Expires, DateTime.UtcNow));

        var documents = await _transport.Messages.Find(filter)
            .SortBy(x => x.Posted)
            .ToListAsync(token);

        if (documents.Count == 0) return;

        var envelopes = new List<Envelope>(documents.Count);
        var damaged = new List<Envelope>();
        foreach (var document in documents)
        {
            try
            {
                envelopes.Add(EnvelopeSerializer.Deserialize(document.Body));
            }
            catch (Exception e)
            {
                // A body that cannot be read would be returned by every poll until it expires, and would hold back
                // every message behind it. Delete it and carry on with the rest.
                _logger.LogError(e, "Discarding the control message {MessageId} for node {NodeId}: its body cannot be deserialized",
                    document.Id, _transport.Options.UniqueNodeId);
                damaged.Add(new Envelope { Id = document.Id });
            }
        }

        // The buffered receiver acknowledges every envelope on receipt, so one delete for the whole batch is
        // the acknowledgement.
        if (envelopes.Count > 0) await _receiver.ReceivedAsync(this, envelopes.ToArray());
        envelopes.AddRange(damaged);
        await _transport.DeleteEnvelopesAsync(envelopes);
    }
}
