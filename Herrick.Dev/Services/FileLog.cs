namespace Herrick.Dev.Services;

/// <summary>
/// Keeps warnings and errors for two weeks, in a text file for each day, as nobody watches the console of an app that runs
/// in the background.
/// </summary>
public sealed class FileLog(string folder) : ILoggerProvider
{
    const int DaysKept = 14;

    readonly Lock gate = new();

    public ILogger CreateLogger(string category) => new Writer(this, category);

    public void Dispose()
    {
    }

    void Write(string line)
    {
        lock (gate)
        {
            var file = new FileInfo(Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd}.log"));
            if (!file.Exists)
            {
                file.Directory.Create();
                foreach (var old in file.Directory.GetFiles("*.log").Where(f => f.LastWriteTime < DateTime.Now.AddDays(-DaysKept)))
                {
                    old.Delete();
                }
            }
            File.AppendAllText(file.FullName, line);
        }
    }

    sealed class Writer(FileLog log, string category) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception exception, Func<TState, Exception, string> format)
        {
            if (IsEnabled(level))
            {
                log.Write($"{DateTime.Now:HH:mm:ss} {level} {category}: {format(state, exception)}{Environment.NewLine}"
                    + (exception is null ? "" : exception + Environment.NewLine));
            }
        }
    }
}
