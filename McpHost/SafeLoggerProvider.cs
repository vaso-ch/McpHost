using McpHost.Core.Diagnostics;
using Microsoft.Extensions.Logging;
namespace McpHost;

// The framework/SDK formatter may contain headers, request bodies or arbitrary exception messages.
// Never invoke it, inspect state, or persist category/scope strings supplied by libraries.
public sealed class SafeLoggerProvider(DiagnosticsHub diagnostics) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new SafeLogger(diagnostics);
    public void Dispose() { }
    private sealed class SafeLogger(DiagnosticsHub diagnostics) : ILogger
    {
        private readonly AuthFailureLimiter _limiter = new();
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { if (IsEnabled(level) && _limiter.TryAcquire()) diagnostics.Log(DiagnosticCode.SdkFailure, exception); }
    }
}
