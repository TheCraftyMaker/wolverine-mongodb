using Microsoft.Extensions.Logging;

namespace Wolverine.MongoDB.Internals;

internal static class RecoveryHandOff
{
    /// <summary>
    /// Hands the envelopes that orphan recovery claimed for this node to a listener or a sender, one at a time. When
    /// <paramref name="handOver"/> throws, or <paramref name="token"/> is cancelled before the next envelope, the envelopes
    /// the receiver never took go to <paramref name="release"/>, because no recovery path frees a row that a live node owns.
    /// A hand-off failure is rethrown after the release. A cancellation stops the hand-off without an exception.
    /// Set <paramref name="failedMayBeTaken"/> when the receiver may already hold the envelope it threw on: that envelope is
    /// then kept, because releasing it would let another node process or send it a second time. <paramref name="unit"/> is
    /// the listener or destination, for the log message of a failed release.
    /// </summary>
    public static async Task HandOverAsync(IReadOnlyList<Envelope> claimed, Func<Envelope, Task> handOver,
        bool failedMayBeTaken, Func<IReadOnlyList<Envelope>, Task> release, ILogger logger, object unit,
        CancellationToken token)
    {
        for (var i = 0; i < claimed.Count; i++)
        {
            if (token.IsCancellationRequested)
            {
                await releaseRestAsync(claimed, i, release, logger, unit, token);
                return;
            }

            try
            {
                await handOver(claimed[i]);
            }
            catch (Exception)
            {
                await releaseRestAsync(claimed, failedMayBeTaken ? i + 1 : i, release, logger, unit, token);
                throw;
            }
        }
    }

    private static async Task releaseRestAsync(IReadOnlyList<Envelope> claimed, int start,
        Func<IReadOnlyList<Envelope>, Task> release, ILogger logger, object unit, CancellationToken token)
    {
        if (start >= claimed.Count)
        {
            return;
        }

        var rest = claimed.Skip(start).ToList();
        try
        {
            await release(rest);
        }
        catch (Exception e)
        {
            // The release failure is logged, not rethrown, so the caller still gets the hand-off failure. On shutdown it is
            // only a warning, because the runtime then releases every row this node owns.
            logger.Log(token.IsCancellationRequested ? LogLevel.Warning : LogLevel.Error, e,
                "Error trying to release {Count} recovered messages for {Unit} back to any node", rest.Count, unit);
        }
    }
}
