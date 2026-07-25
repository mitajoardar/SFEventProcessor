using Microsoft.Extensions.Logging;

namespace LoanEventProcessor;

/// <summary>
/// Minimal <see cref="ILogger{T}"/> implementation that writes directly to
/// the console instead of going through Microsoft.Extensions.Logging's
/// console provider. Registered as the open generic for <c>ILogger&lt;&gt;</c>
/// in <c>Program.cs</c>. Does not honor <c>appsettings.json</c>'s
/// <c>Logging.LogLevel</c> section - <see cref="IsEnabled"/> always returns
/// <see langword="true"/>.
/// </summary>
public sealed class SimpleConsoleLogger<T> : ILogger<T>
{
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} [{logLevel}] {typeof(T).Name}: {message}");

        if (exception is not null)
        {
            Console.WriteLine(exception);
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        private NullScope()
        {
        }

        public void Dispose()
        {
        }
    }
}
