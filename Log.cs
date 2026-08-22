namespace DivaScanner.WinForms;

/// <summary>
/// Log severity levels for filtering and routing.
/// </summary>
public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// Central log sink. Writes to a rolling file and hands lines to the UI when one
/// is attached, so diagnostics survive a crash and do not depend on the window.
/// </summary>
public static class Log
{
    private static readonly object _lock = new();
    private static LogLevel _minLevel = LogLevel.Info;
    private static Action<string>? _uiSink;

    /// <summary>
    /// Minimum level to record; messages below this are discarded.
    /// Debug is off by default to avoid flooding the log.
    /// </summary>
    public static LogLevel MinLevel
    {
        get
        {
            lock (_lock) { return _minLevel; }
        }
        set
        {
            lock (_lock) { _minLevel = value; }
        }
    }

    /// <summary>
    /// Optional UI sink for formatted log lines. If set, each line is passed here
    /// after being written to the file, so the UI can display it in real time.
    /// </summary>
    public static Action<string>? UiSink
    {
        get
        {
            lock (_lock) { return _uiSink; }
        }
        set
        {
            lock (_lock) { _uiSink = value; }
        }
    }

    /// <summary>
    /// Path to the active log file. The file rolls over when it exceeds 5 MB.
    /// </summary>
    public static string LogPath
    {
        get { return Path.Combine(AppContext.BaseDirectory, "divascanner.log"); }
    }

    /// <summary>
    /// Record a debug message. Debug messages are off by default to avoid noise.
    /// </summary>
    public static void Debug(string category, string message)
    {
        WriteLog(LogLevel.Debug, category, message);
    }

    /// <summary>
    /// Record an informational message.
    /// </summary>
    public static void Info(string category, string message)
    {
        WriteLog(LogLevel.Info, category, message);
    }

    /// <summary>
    /// Record a warning message.
    /// </summary>
    public static void Warn(string category, string message)
    {
        WriteLog(LogLevel.Warn, category, message);
    }

    /// <summary>
    /// Record an error message.
    /// </summary>
    public static void Error(string category, string message)
    {
        WriteLog(LogLevel.Error, category, message);
    }

    /// <summary>
    /// Record an error with exception details. Logs the exception type, message, and first stack line.
    /// </summary>
    public static void Error(string category, Exception ex)
    {
        var stackLine = ex.StackTrace?.Split('\n').FirstOrDefault() ?? "";
        var msg = $"{ex.GetType().Name}: {ex.Message} | {stackLine.Trim()}";
        WriteLog(LogLevel.Error, category, msg);
    }

    /// <summary>
    /// Write a session header line to mark distinct runs. Called at startup.
    /// </summary>
    public static void Session(string header)
    {
        var sep = $"===== {header} {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====";
        WriteLog(LogLevel.Info, "Session", sep);
    }

    private static void WriteLog(LogLevel level, string category, string message)
    {
        Action<string>? sink;
        string line;

        lock (_lock)
        {
            if (level < _minLevel) return;

            // Format: HH:mm:ss.fff [Level] [Category] Message
            line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] [{category}] {message}";
            sink = _uiSink;

            try
            {
                var path = LogPath;
                EnsureRolling(path);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch
            {
                // Logging must never break the app; silently ignore write failures
            }
        }

        // Outside the lock on purpose: the sink touches the UI, which may marshal
        // to the UI thread. If that thread were waiting on this lock we would deadlock.
        try
        {
            sink?.Invoke(line);
        }
        catch
        {
            // UI sink failure must also not break the app
        }
    }

    private static void EnsureRolling(string path)
    {
        // Check if the file exists and exceeds 5 MB
        if (!File.Exists(path)) return;

        var info = new FileInfo(path);
        if (info.Length <= 5 * 1024 * 1024) return;

        // Roll over: rename current to .1 and create a new file
        try
        {
            var rollover = path + ".1";
            if (File.Exists(rollover)) File.Delete(rollover);
            File.Move(path, rollover, overwrite: true);
        }
        catch
        {
            // If rolling fails, just keep appending to the existing file
        }
    }
}
