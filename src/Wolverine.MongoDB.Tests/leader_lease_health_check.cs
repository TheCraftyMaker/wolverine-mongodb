using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Shouldly;
using Wolverine.MongoDB.Internals;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// The leader reports a lost lock at 75% of the lease, and Wolverine renews the lease once per health check.
/// A lease whose 75% mark falls before the next health check makes the leader step down on every check.
/// </summary>
[Collection("mongodb")]
public class leader_lease_health_check
{
    private readonly AppFixture _fixture;
    public leader_lease_health_check(AppFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData(12, 10, false)]
    [InlineData(13, 10, false)]
    [InlineData(14, 10, true)]
    [InlineData(60, 10, true)]
    [InlineData(5, 1, true)]
    [InlineData(1, 1, false)]
    public void the_lease_must_stay_leader_until_the_next_health_check(int leaseSeconds, int pollingSeconds, bool expected)
    {
        MongoDbMessageStore.LeaseCoversHealthCheck(TimeSpan.FromSeconds(leaseSeconds), TimeSpan.FromSeconds(pollingSeconds))
            .ShouldBe(expected);
    }

    [Fact]
    public async Task a_balanced_host_warns_when_the_lease_is_too_short_for_the_health_check_interval()
    {
        var logs = await startAndCollectWarnings(TimeSpan.FromSeconds(12));

        logs.ShouldContain(x => x.Contains("LockLeaseDuration") && x.Contains("HealthCheckPollingTime"));
    }

    [Fact]
    public async Task a_balanced_host_with_a_long_enough_lease_does_not_warn()
    {
        var logs = await startAndCollectWarnings(TimeSpan.FromSeconds(30));

        logs.ShouldNotContain(x => x.Contains("LockLeaseDuration"));
    }

    private async Task<List<string>> startAndCollectWarnings(TimeSpan lease)
    {
        await _fixture.ClearAll();
        var provider = new CollectingLoggerProvider();

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(provider))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName, mongo => mongo.LockLeaseDuration = lease);
            }).StartAsync(TestContext.Current.CancellationToken);

        return provider.Warnings.ToList();
    }

    private sealed class CollectingLoggerProvider : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _warnings = new();

        public IEnumerable<string> Warnings => _warnings;

        public ILogger CreateLogger(string categoryName) => new Collector(_warnings);

        public void Dispose()
        {
        }

        private sealed class Collector(System.Collections.Concurrent.ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning) warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}
