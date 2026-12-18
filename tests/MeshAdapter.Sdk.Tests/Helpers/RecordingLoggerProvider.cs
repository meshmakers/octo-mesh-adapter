using Microsoft.Extensions.Logging;

namespace MeshAdapter.Sdk.Tests.Helpers;

public sealed record RecordedLogEntry(string Category, LogLevel Level, string Message, Exception? Exception)
{
    public EventId EventId { get; init; }

    /// <summary>The structured properties of the entry.</summary>
    public IReadOnlyList<KeyValuePair<string, object?>> Properties { get; init; } = [];
}

public sealed class RecordingLoggerProvider : ILoggerProvider
{
    private readonly List<RecordedLogEntry> _entries = [];

    public IReadOnlyList<RecordedLogEntry> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.ToList();
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);

    public ILogger<T> CreateLogger<T>() => new Logger<T>(new LoggerFactory([this]));

    public void Dispose()
    {
    }

    private void Add(RecordedLogEntry entry)
    {
        lock (_entries)
        {
            _entries.Add(entry);
        }
    }

    private sealed class RecordingLogger(RecordingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            owner.Add(new RecordedLogEntry(category, logLevel, formatter(state, exception), exception)
            {
                EventId = eventId,
                Properties = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToList() ?? []
            });
        }
    }
}
