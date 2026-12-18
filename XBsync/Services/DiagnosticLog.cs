using System.Diagnostics;

namespace XBsync.Services;

// Only developer-defined stages, exception types/HRESULTs, stack method names and
// HTTP status numbers are persisted. Never serialize exceptions, HTTP bodies,
// request URLs, user identifiers, auth headers, SAS addresses, or local save paths.
internal static class DiagnosticLog
{
    private static readonly object Gate = new();
    internal static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XBsync", "Logs");

    internal static string Write(string stage, Exception? exception = null, int? status = null)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        try
        {
            var line = $"{DateTimeOffset.UtcNow:O} [{id}] {stage}";
            if (status.HasValue) line += $" HTTP {status.Value}";
            for (var current = exception; current is not null; current = current.InnerException)
            {
                line += $" | {current.GetType().Name} (0x{current.HResult:X8})";
                var frames = new StackTrace(current, false).GetFrames();
                if (frames is not null)
                    line += " at " + string.Join(" > ", frames.Take(12).Select(frame =>
                    {
                        var method = frame.GetMethod();
                        return method is null ? "unknown" : method.DeclaringType?.Name + "." + method.Name;
                    }));
            }
            lock (Gate)
            {
                Directory.CreateDirectory(DirectoryPath);
                var path = Path.Combine(DirectoryPath, "xbsync.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
                    File.Move(path, Path.Combine(DirectoryPath, "xbsync.previous.log"), true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch { /* Diagnostics must never break the operation being reported. */ }
        return id;
    }
}
