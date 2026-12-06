namespace ID14.Service;

/// <summary>
/// Plain text log in %ProgramData%\iD14 Open Driver\service.log (rolled over at 5 MB), so the
/// service's information messages survive when it runs as a Windows service.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    const long MaxBytes = 5 * 1024 * 1024;
    readonly object _lock = new();
    readonly string _path;
    StreamWriter? _w;

    public FileLoggerProvider(string path) { _path = path; }

    public ILogger CreateLogger(string category) => new Logger(this, category.Split('.').Last());

    void Write(string line)
    {
        lock (_lock)
        {
            try
            {
                if (_w == null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                        File.Move(_path, Path.ChangeExtension(_path, ".old.log"), true);
                    _w = new StreamWriter(new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                }
                _w.WriteLine(line);
                if (_w.BaseStream.Length > MaxBytes) { _w.Dispose(); _w = null; }
            }
            catch { /* logging must never take the service down */ }
        }
    }

    public void Dispose() { lock (_lock) { _w?.Dispose(); _w = null; } }

    sealed class Logger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> fmt)
        {
            if (!IsEnabled(level)) return;
            string lv = level switch { LogLevel.Warning => "WARN ", LogLevel.Error => "ERROR", LogLevel.Critical => "FATAL", _ => "info " };
            owner.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {lv} {category}: {fmt(state, e)}{(e != null ? " | " + e : "")}");
        }
    }
}
