using Shouldly;
using Wolverine.MongoDB.Internals;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// <see cref="RecoveryIsolation"/> runs the steps of a recovery tick and the listeners and destinations of each step
/// (#359). These facts need no MongoDB.
/// </summary>
public class recovery_unit_isolation
{
    private readonly List<string> _ran = [];
    private readonly List<(string Unit, Exception Error)> _logged = [];

    private Task runAsync(IEnumerable<string> units, Func<string, CancellationToken, Task> recover, CancellationToken token)
        => RecoveryIsolation.RunEachAsync(units, async (unit, t) =>
        {
            _ran.Add(unit);
            await recover(unit, t);
        }, (e, unit) => _logged.Add((unit, e)), token);

    [Fact]
    public async Task every_unit_runs_when_none_fails()
    {
        await runAsync(["incoming", "outgoing", "replay"], (_, _) => Task.CompletedTask, CancellationToken.None);

        _ran.ShouldBe(["incoming", "outgoing", "replay"]);
        _logged.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failing_unit_does_not_stop_the_units_after_it()
    {
        var failure = new InvalidOperationException("no transport");

        await runAsync(["aaa-unknown://queue/x", "local://one", "local://two"],
            (unit, _) => unit.StartsWith("aaa") ? throw failure : Task.CompletedTask, CancellationToken.None);

        _ran.ShouldBe(["aaa-unknown://queue/x", "local://one", "local://two"]);
        _logged.ShouldHaveSingleItem().ShouldBe(("aaa-unknown://queue/x", failure));
    }

    [Fact]
    public async Task every_failing_unit_is_logged_under_its_own_name()
    {
        await runAsync(["incoming", "outgoing", "replay"],
            (unit, _) => unit == "replay" ? Task.CompletedTask : throw new InvalidOperationException(unit),
            CancellationToken.None);

        _ran.ShouldBe(["incoming", "outgoing", "replay"]);
        _logged.Select(x => x.Unit).ShouldBe(["incoming", "outgoing"]);
        _logged.Select(x => x.Error.Message).ShouldBe(["incoming", "outgoing"]);
    }

    [Fact]
    public async Task cancellation_during_a_unit_ends_the_run_and_is_not_logged()
    {
        using var shutdown = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => runAsync(["first", "second"], async (_, t) =>
        {
            await shutdown.CancelAsync();
            t.ThrowIfCancellationRequested();
        }, shutdown.Token));

        _ran.ShouldBe(["first"]);
        _logged.ShouldBeEmpty();
    }

    [Fact]
    public async Task any_exception_after_cancellation_is_not_logged()
    {
        using var shutdown = new CancellationTokenSource();

        // A driver call interrupted by shutdown need not throw OperationCanceledException.
        await Should.ThrowAsync<InvalidOperationException>(() => runAsync(["first", "second"], async (_, _) =>
        {
            await shutdown.CancelAsync();
            throw new InvalidOperationException("connection closed");
        }, shutdown.Token));

        _ran.ShouldBe(["first"]);
        _logged.ShouldBeEmpty();
    }

    [Fact]
    public async Task cancellation_between_units_stops_before_the_next_unit()
    {
        using var shutdown = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => runAsync(["first", "second"],
            (_, _) => shutdown.CancelAsync(), shutdown.Token));

        _ran.ShouldBe(["first"]);
        _logged.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_already_cancelled_run_starts_no_unit()
    {
        await Should.ThrowAsync<OperationCanceledException>(() => runAsync(["first"], (_, _) => Task.CompletedTask,
            new CancellationToken(canceled: true)));

        _ran.ShouldBeEmpty();
        _logged.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_operation_canceled_exception_without_shutdown_is_a_failure()
    {
        // A timeout inside a unit is that unit failing, not the agent stopping.
        await runAsync(["first", "second"],
            (unit, _) => unit == "first" ? throw new TaskCanceledException("timed out") : Task.CompletedTask,
            CancellationToken.None);

        _ran.ShouldBe(["first", "second"]);
        _logged.ShouldHaveSingleItem().Unit.ShouldBe("first");
    }
}
