using System.Diagnostics;
using System.Text;
using Dalamud.Plugin.Services;

namespace SirenAtlas.Runtime;

public sealed class AtlasLogger : IDisposable
{
    private const int MaxBufferedLines = 400;

    private readonly IPluginLog pluginLog;
    private readonly object gate = new();
    private readonly List<string> buffer = new(MaxBufferedLines);
    private readonly string logDirectory;
    private readonly string logFilePath;
    private StreamWriter? writer;

    public string LogDirectory => logDirectory;
    public string LogFilePath => logFilePath;

    public AtlasLogger(string configDir, IPluginLog pluginLog)
    {
        this.pluginLog = pluginLog;
        logDirectory = Path.Combine(configDir, "logs");
        logFilePath = Path.Combine(logDirectory, $"SirenAtlas-{DateTime.Now:yyyyMMdd}.log");
        try
        {
            Directory.CreateDirectory(logDirectory);
            var stream = new FileStream(logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex)
        {
            pluginLog.Warning(ex, "[SirenAtlas] Failed to open log file at {Path}", logFilePath);
        }
    }

    public void Info(string category, string message) => Write("INF", category, message, null);
    public void Warn(string category, string message) => Write("WRN", category, message, null);
    public void Error(string category, string message, Exception? ex = null) => Write("ERR", category, message, ex);

    public string[] SnapshotLines()
    {
        lock (gate) return [.. buffer];
    }

    public string GetAllText()
    {
        lock (gate) return string.Join(Environment.NewLine, buffer);
    }

    public void ClearBuffer()
    {
        lock (gate) buffer.Clear();
    }

    public void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(logDirectory);
            Process.Start(new ProcessStartInfo { FileName = logDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Warn("UI", $"无法打开日志目录: {ex.Message}");
        }
    }

    private void Write(string level, string category, string message, Exception? ex)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] [{category}] {message}";
        lock (gate)
        {
            buffer.Add(line);
            if (buffer.Count > MaxBufferedLines)
                buffer.RemoveAt(0);
            try
            {
                writer?.WriteLine(line);
                if (ex != null) writer?.WriteLine(ex.ToString());
            }
            catch
            {
            }
        }

        switch (level)
        {
            case "ERR": pluginLog.Error(ex, "[SirenAtlas] [{Cat}] {Msg}", category, message); break;
            case "WRN": pluginLog.Warning("[SirenAtlas] [{Cat}] {Msg}", category, message); break;
            default: pluginLog.Info("[SirenAtlas] [{Cat}] {Msg}", category, message); break;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            try { writer?.Dispose(); } catch { }
            writer = null;
        }
    }
}
