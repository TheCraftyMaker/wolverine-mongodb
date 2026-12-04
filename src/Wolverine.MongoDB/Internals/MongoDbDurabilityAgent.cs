using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.MongoDB.Internals;

public class MongoDbDurabilityAgent : IAgent
{
    private readonly IWolverineRuntime _runtime;
    private readonly MongoDbMessageStore _parent;
    private readonly DurabilitySettings _settings;
    private readonly ILogger<MongoDbDurabilityAgent> _logger;

    private Task? _recoveryTask;
    private Task? _scheduledJob;
    private Task? _nodeRecordPruning;
    private Task? _orphanSweep;

    private readonly CancellationTokenSource _cancellation = new();
    private readonly CancellationTokenSource _combined;

    public MongoDbDurabilityAgent(IWolverineRuntime runtime, MongoDbMessageStore parent)
    {
        _runtime = runtime;
        _parent = parent;
        _settings = runtime.DurabilitySettings;

        Uri = new Uri($"{PersistenceConstants.AgentScheme}://mongodb/durability");

        _logger = runtime.LoggerFactory.CreateLogger<MongoDbDurabilityAgent>();

        _combined = CancellationTokenSource.CreateLinkedTokenSource(runtime.Cancellation, _cancellation.Token);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        StartTimers();
        Status = AgentStatus.Running;
        return Task.CompletedTask;
    }

    internal void StartTimers()
    {
        var recoveryStart = _settings.ScheduledJobFirstExecution.Add(new Random().Next(0, 1000).Milliseconds());

        // The loops read this copy, never _combined itself: StopAsync disposes _combined once its bounded
        // wait ends, and a loop still running past that wait would throw ObjectDisposedException on
        // _combined.Token. A token stays readable after its source is disposed.
        var token = _combined.Token;

        _recoveryTask = Task.Run(async () =>
        {
            await Task.Delay(recoveryStart, token);
            using var timer = new PeriodicTimer(_settings.ScheduledJobPollingTime);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await RecoverAsync(token);
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    _logger.LogError(e, "Recovery loop tick failed");
                }

                await timer.WaitForNextTickAsync(token);
            }
        }, token);

        _scheduledJob = Task.Run(async () =>
        {
            await Task.Delay(recoveryStart, token);
            using var timer = new PeriodicTimer(_settings.ScheduledJobPollingTime);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await runScheduledJobs(token);
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    _logger.LogError(e, "Scheduled-job loop tick failed");
                }

                await timer.WaitForNextTickAsync(token);
            }
        }, token);

        startNodeRecordPruning(token);
        startOrphanSweep(recoveryStart, token);
    }

    /// <summary>
    /// Runs one recovery tick. Each step runs even when an earlier step fails, so a failing inbox or outbox pass does not
    /// stop dead-letter replay.
    /// </summary>
    internal Task RecoverAsync(CancellationToken token)
    {
        (string Name, Func<CancellationToken, Task> Run)[] steps =
        [
            ("incoming recovery", t => _parent.RecoverOrphanedIncomingAsync(_runtime, t)),
            ("outgoing recovery", t => _parent.RecoverOrphanedOutgoingAsync(_runtime, t)),
            ("dead-letter replay", _parent.ReplayDeadLettersAsync)
        ];

        return RecoveryIsolation.RunEachAsync(steps, (step, t) => step.Run(t),
            (e, step) => _logger.LogError(e, "Recovery step {Step} failed", step.Name), token);
    }

    /// <summary>
    /// Whether this agent prunes node records: node records exist on the Main store only (GH-3701), and
    /// a non-positive <see cref="DurabilitySettings.NodeRecordPruningPeriod"/> switches the loop off.
    /// </summary>
    internal bool PrunesNodeRecords
        => _parent.Role == MessageStoreRole.Main && _settings.NodeRecordPruningPeriod > TimeSpan.Zero;

    /// <summary>
    /// First pruning pass: held back from startup, but never past the configured period itself — a host
    /// that asks for a short period is asking to see pruning promptly. Same rule as the RDBMS agent.
    /// </summary>
    internal static TimeSpan PruningStartDelay(DurabilitySettings settings)
        => settings.NodeRecordPruningPeriod < TimeSpan.FromMinutes(1)
            ? settings.NodeRecordPruningPeriod
            : TimeSpan.FromMinutes(1);

    private void startNodeRecordPruning(CancellationToken token)
    {
        if (!PrunesNodeRecords) return;

        _nodeRecordPruning = Task.Run(async () =>
        {
            await Task.Delay(PruningStartDelay(_settings), token);
            using var timer = new PeriodicTimer(_settings.NodeRecordPruningPeriod);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _parent.PruneNodeRecordsAsync(_settings, token);
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    // Housekeeping must never take the agent down.
                    _logger.LogError(e, "Node-record pruning pass failed");
                }

                await timer.WaitForNextTickAsync(token);
            }
        }, token);
    }

    /// <summary>
    /// Whether this agent runs the dead-node ownership sweep. Solo mode has no peers to orphan anything,
    /// so the timer is never created — same rule as the RDBMS agent (GH-3971).
    /// </summary>
    internal bool RunsOrphanSweep => _settings.Mode != DurabilityMode.Solo;

    /// <summary>
    /// GH-3971 parity: the dead-node ownership sweep used to ride the recovery loop, which tied its cadence
    /// to <see cref="DurabilitySettings.ScheduledJobPollingTime"/> — slowing scheduled-message polling also
    /// delayed orphan release — and let one sweep issue an unbounded update. It now runs on its own timer
    /// at <see cref="DurabilitySettings.OrphanedMessageSweepPollingTime"/>, releasing in bounded batches.
    /// The two-tick confirmation is unchanged: "tick" now means one sweep.
    /// </summary>
    private void startOrphanSweep(TimeSpan firstDelay, CancellationToken token)
    {
        if (!RunsOrphanSweep) return;

        _orphanSweep = Task.Run(async () =>
        {
            await Task.Delay(firstDelay, token);
            using var timer = new PeriodicTimer(_settings.OrphanedMessageSweepPollingTime);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await SweepOrphanedOwnershipAsync(token);
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    _logger.LogError(e, "Orphaned-message sweep failed");
                }

                await timer.WaitForNextTickAsync(token);
            }
        }, token);
    }

    /// <summary>
    /// Runs one dead-node ownership sweep. A store that is not Main judges liveness by the Main store's nodes.
    /// </summary>
    internal Task<int> SweepOrphanedOwnershipAsync(CancellationToken token)
        => _parent.ReleaseDeadNodeOwnershipAsync(token, _runtime.Storage.Nodes);

    private async Task runScheduledJobs(CancellationToken token)
    {
        try
        {
            if (!await _parent.TryAttainScheduledJobLockAsync(token))
            {
                return;
            }
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogError(e, "Error trying to attain the scheduled job lock");
            return;
        }

        try
        {
            await _parent.PublishDueScheduledMessagesAsync(_runtime, token);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogError(e, "Error while trying to process scheduled messages");
        }
        finally
        {
            try
            {
                await _parent.ReleaseScheduledJobLockAsync();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to release the scheduled job lock");
            }
        }
    }

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private int _stopping;

    /// <summary>
    /// Cancels, then awaits both loops (bounded) before disposing their CancellationTokenSources.
    /// Once this returns, no new recovery-tick claim writes will be issued, so the node document
    /// delete that follows (NodeAgentController.StopAsync -> stopAllAgentsAsync,
    /// external/wolverine/src/Wolverine/Runtime/Agents/NodeAgentController.cs:120,136) is safe.
    ///
    /// This shrinks but cannot close the shutdown-ordering window: WolverineRuntime.HostService
    /// releases this node's ownership (ReleaseAllOwnershipAsync,
    /// external/wolverine/src/Wolverine/Runtime/WolverineRuntime.HostService.cs:390) BEFORE
    /// tearing down agents (:412), so a tick already in flight at :390 can still re-claim
    /// envelopes before it observes cancellation here. That ordering belongs to Wolverine core,
    /// not this provider — document it, don't try to compensate for it.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 1) return;

        try
        {
            await _cancellation.CancelAsync();

            var loops = new[] { _recoveryTask, _scheduledJob, _nodeRecordPruning, _orphanSweep }.Where(t => t is not null).Select(t => t!).ToArray();
            if (loops.Length > 0)
            {
                try
                {
                    await Task.WhenAll(loops).WaitAsync(StopTimeout, cancellationToken);
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning(
                        "MongoDB durability loops did not observe cancellation within {Timeout}; " +
                        "continuing shutdown. In-flight recovery writes may still be in progress.",
                        StopTimeout);
                }
                catch (OperationCanceledException)
                {
                    // Expected: the loops await PeriodicTimer/Task.Delay on the linked token, so
                    // they complete in the Canceled state. Also covers an aborting caller's token.
                }
            }
        }
        finally
        {
            // Dispose the linked source before the source it links. A loop that outlived the bounded wait
            // reads only its copied token, which stays readable after the source is disposed.
            _combined.Dispose();
            _cancellation.Dispose();
            Status = AgentStatus.Stopped;
        }
    }

    public Uri Uri { get; set; }
    public AgentStatus Status { get; set; }

    public string Description => $"Wolverine MongoDB durability agent for {Uri} — recovers persisted inbox/outbox messages and runs scheduled jobs against the MongoDB message store.";
}
