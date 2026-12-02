using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// Records each error a host logs as <c>{category}: {message}</c>. With a <paramref name="categoryPrefix"/>, it records only the
/// errors of categories that start with it.
/// </summary>
internal sealed class ErrorCapture(ConcurrentQueue<string> errors, string categoryPrefix = "") : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, errors, categoryPrefix);
    public void Dispose() { }

    private sealed class Logger(string category, ConcurrentQueue<string> errors, string categoryPrefix) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel)
            => logLevel >= LogLevel.Error && category.StartsWith(categoryPrefix, StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) errors.Enqueue($"{category}: {formatter(state, exception)}");
        }
    }
}
