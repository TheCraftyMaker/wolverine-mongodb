using System.Collections.Concurrent;
using System.Reflection;
using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Shouldly;
using Wolverine.MongoDB.Internals;
using Wolverine.Tracking;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// <see cref="MongoDbDurabilityAgent.StopAsync"/> must await its recovery/scheduled-job loops
/// (bounded) before returning, so a caller that treats StopAsync's completion as "safe to tear
/// down the node" (NodeAgentController.stopAllAgentsAsync -> node-document delete) is not racing
/// a loop iteration that is still mid-flight. Reflection reaches the private fields instead of
/// adding test-only accessors to the production type.
/// </summary>
[Collection("mongodb")]
public class durability_agent_shutdown
{
    private readonly AppFixture _fixture;
    public durability_agent_shutdown(AppFixture fixture) => _fixture = fixture;

    private static Task? PrivateTask(MongoDbDurabilityAgent agent, string fieldName)
    {
        var field = typeof(MongoDbDurabilityAgent).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task?)field.GetValue(agent);
    }

    private static CancellationTokenSource PrivateCancellationSource(MongoDbDurabilityAgent agent)
    {
        var field = typeof(MongoDbDurabilityAgent).GetField("_cancellation", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (CancellationTokenSource)field.GetValue(agent)!;
    }

    private async Task<(IHost Host, MongoDbDurabilityAgent Agent)> StartAgent()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = TimeSpan.Zero;
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
            }).StartAsync();

        var runtime = host.GetRuntime();
        var store = _fixture.BuildMessageStore();
        var agent = new MongoDbDurabilityAgent(runtime, store);
        await agent.StartAsync(CancellationToken.None);

        return (host, agent);
    }

    [Fact]
    public async Task stop_async_awaits_both_loops_before_returning()
    {
        await _fixture.ClearAll();
        var (host, agent) = await StartAgent();
        using var _ = host;

        await agent.StopAsync(CancellationToken.None);

        var recoveryTask = PrivateTask(agent, "_recoveryTask");
        var scheduledJobTask = PrivateTask(agent, "_scheduledJob");
        Assert.NotNull(recoveryTask);
        Assert.NotNull(scheduledJobTask);
        recoveryTask!.IsCompleted.ShouldBeTrue(
            "StopAsync must not return while the recovery loop is still running");
        scheduledJobTask!.IsCompleted.ShouldBeTrue(
            "StopAsync must not return while the scheduled-job loop is still running");
        agent.Status.ShouldBe(AgentStatus.Stopped);
    }

    [Fact]
    public async Task stop_async_disposes_the_cancellation_token_sources()
    {
        // Loop-completion timing races with how far a tick has gotten (PeriodicTimer's
        // cancellation resolves synchronously, but Task.Delay's does not), so disposal is
        // the deterministic signal that StopAsync actually tore its CTSes down instead of
        // just firing cancellation and returning.
        await _fixture.ClearAll();
        var (host, agent) = await StartAgent();
        using var _ = host;

        await agent.StopAsync(CancellationToken.None);

        var cancellation = PrivateCancellationSource(agent);
        Should.Throw<ObjectDisposedException>(() => cancellation.Cancel());
    }

    [Fact]
    public async Task second_stop_async_is_idempotent()
    {
        await _fixture.ClearAll();
        var (host, agent) = await StartAgent();
        using var _ = host;

        await agent.StopAsync(CancellationToken.None);
        await agent.StopAsync(CancellationToken.None);

        agent.Status.ShouldBe(AgentStatus.Stopped);
    }

    /// <summary>
    /// A scheduled-job tick that stopping cancels is shutdown, not a failure. The tick runs after the agent's own
    /// cancellation has fired, so the lock attempt observes a cancelled token at once.
    /// </summary>
    [Fact]
    public async Task a_scheduled_job_tick_cancelled_by_shutdown_logs_no_error()
    {
        await _fixture.ClearAll();
        var errors = new ConcurrentQueue<string>();
        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(new ErrorCapture(errors)))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
            }).StartAsync(TestContext.Current.CancellationToken);

        var agent = new MongoDbDurabilityAgent(host.GetRuntime(), _fixture.BuildMessageStore());
        var cancellation = PrivateCancellationSource(agent);
        await cancellation.CancelAsync();

        var tick = (Task)typeof(MongoDbDurabilityAgent)
            .GetMethod("runScheduledJobs", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(agent, [cancellation.Token])!;
        try
        {
            await tick;
        }
        catch (OperationCanceledException)
        {
            // The loop that calls the tick ends on cancellation, like the other durability loops.
        }

        errors.Where(x => x.StartsWith(typeof(MongoDbDurabilityAgent).FullName!)).ShouldBeEmpty();
    }

    private sealed class ErrorCapture(ConcurrentQueue<string> errors) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, errors);
        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error) errors.Enqueue($"{category}: {formatter(state, exception)}");
            }
        }
    }
}
