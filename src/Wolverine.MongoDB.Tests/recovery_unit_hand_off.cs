using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// <see cref="RecoveryHandOff"/> hands claimed envelopes to a listener or a sender and releases the ones it never took.
/// These facts need no MongoDB.
/// </summary>
public class recovery_unit_hand_off
{
    private readonly Envelope[] _claimed = [ObjectMother.Envelope(), ObjectMother.Envelope(), ObjectMother.Envelope()];
    private readonly List<Envelope> _taken = [];
    private readonly List<Envelope> _released = [];
    private readonly RecordingLogger _logger = new();

    private Task handOverAsync(Func<Envelope, Task> handOver, bool failedMayBeTaken, CancellationToken token,
        Func<IReadOnlyList<Envelope>, Task>? release = null)
        => RecoveryHandOff.HandOverAsync(_claimed, async envelope =>
        {
            await handOver(envelope);
            _taken.Add(envelope);
        }, failedMayBeTaken, release ?? (rest =>
        {
            _released.AddRange(rest);
            return Task.CompletedTask;
        }), _logger, "local://unit", token);

    private Func<Envelope, Task> throwOn(int index, Exception error)
        => envelope => envelope == _claimed[index] ? Task.FromException(error) : Task.CompletedTask;

    [Fact]
    public async Task every_envelope_taken_releases_nothing()
    {
        await handOverAsync(_ => Task.CompletedTask, failedMayBeTaken: false, CancellationToken.None);

        _taken.ShouldBe(_claimed);
        _released.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failure_releases_the_failed_envelope_and_the_rest_when_it_was_not_taken()
    {
        var error = new InvalidOperationException("the listener was torn down");

        var thrown = await Should.ThrowAsync<InvalidOperationException>(
            () => handOverAsync(throwOn(1, error), failedMayBeTaken: false, CancellationToken.None));

        thrown.ShouldBeSameAs(error);
        _taken.ShouldBe([_claimed[0]]);
        _released.ShouldBe([_claimed[1], _claimed[2]]);
        _logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failure_keeps_the_failed_envelope_when_it_may_have_been_taken()
    {
        var error = new InvalidOperationException("the sender was torn down");

        await Should.ThrowAsync<InvalidOperationException>(
            () => handOverAsync(throwOn(1, error), failedMayBeTaken: true, CancellationToken.None));

        _taken.ShouldBe([_claimed[0]]);
        _released.ShouldBe([_claimed[2]]);
    }

    [Fact]
    public async Task a_failure_on_the_last_envelope_that_may_have_been_taken_releases_nothing()
    {
        var released = false;

        await Should.ThrowAsync<InvalidOperationException>(() => handOverAsync(
            throwOn(2, new InvalidOperationException("boom")), failedMayBeTaken: true, CancellationToken.None, _ =>
            {
                released = true;
                return Task.CompletedTask;
            }));

        released.ShouldBeFalse();
    }

    [Fact]
    public async Task cancellation_stops_the_hand_off_and_releases_the_rest_without_an_exception()
    {
        using var cts = new CancellationTokenSource();

        await handOverAsync(envelope =>
        {
            if (envelope == _claimed[0]) cts.Cancel();
            return Task.CompletedTask;
        }, failedMayBeTaken: false, cts.Token);

        _taken.ShouldBe([_claimed[0]]);
        _released.ShouldBe([_claimed[1], _claimed[2]]);
        _logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_cancelled_token_hands_over_nothing_and_releases_everything()
    {
        await handOverAsync(_ => Task.CompletedTask, failedMayBeTaken: false, new CancellationToken(canceled: true));

        _taken.ShouldBeEmpty();
        _released.ShouldBe(_claimed);
    }

    [Fact]
    public async Task a_failed_release_is_logged_and_does_not_hide_the_hand_off_failure()
    {
        var error = new InvalidOperationException("the listener was torn down");
        var releaseError = new TimeoutException("the database is gone");

        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => handOverAsync(throwOn(0, error),
            failedMayBeTaken: false, CancellationToken.None, _ => Task.FromException(releaseError)));

        thrown.ShouldBeSameAs(error);
        var entry = _logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Error);
        entry.Error.ShouldBeSameAs(releaseError);
        entry.Message.ShouldContain("local://unit");
        entry.Message.ShouldContain("3");
    }

    [Fact]
    public async Task a_failed_release_on_shutdown_is_not_logged_as_an_error()
    {
        await handOverAsync(_ => Task.CompletedTask, failedMayBeTaken: false, new CancellationToken(canceled: true),
            _ => Task.FromException(new TimeoutException("the database is gone")));

        _logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
    }

    private sealed class RecordingLogger : ILogger
    {
        public readonly List<(LogLevel Level, Exception? Error, string Message)> Entries = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}
