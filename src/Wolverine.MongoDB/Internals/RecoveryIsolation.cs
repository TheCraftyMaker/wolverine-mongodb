namespace Wolverine.MongoDB.Internals;

internal static class RecoveryIsolation
{
    /// <summary>
    /// Runs the units of a recovery tick (steps, listeners or destinations) one after another. A unit that throws goes to
    /// <paramref name="logFailure"/> and the units after it still run, so one failing unit does not stop the rest of the tick.
    /// Once <paramref name="token"/> is cancelled, no unit starts, and an exception is not logged: it ends the run.
    /// </summary>
    public static async Task RunEachAsync<T>(IEnumerable<T> units, Func<T, CancellationToken, Task> recover,
        Action<Exception, T> logFailure, CancellationToken token)
    {
        foreach (var unit in units)
        {
            token.ThrowIfCancellationRequested();

            try
            {
                await recover(unit, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                logFailure(e, unit);
            }
        }
    }
}
