namespace Wolverine.MongoDB.Internals;

/// <summary>
/// Runs the units of one recovery tick (a step, a listener, a destination) one after the other. A unit that throws is
/// logged through <c>logFailure</c> and the units after it still run, so one bad unit cannot stop the rest of the tick
/// on every tick (#359). Cancellation is not a failure: it is not logged and it ends the run.
/// </summary>
internal static class RecoveryIsolation
{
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
