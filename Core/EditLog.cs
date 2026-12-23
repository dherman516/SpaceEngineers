// SE2SaveEditor.Core — append-only audit trail.
//
// Every operation the editor performs on a save folder is appended to
// <saveDir>\.backups\editor-log.txt, one timestamped line per event:
// opened save, selected sub-save target, cancelled action, successful write
// (including the backup file it created), failed write, clear-debug-flag, etc.
//
// The log lives inside .backups so it travels with the save folder and the
// game never reads it (the game only loads its own known container files).
// Logging is strictly best-effort: a failure to write the log never fails
// the edit itself.
using System.IO;

namespace SE2SaveEditor.Core;

public static class EditLog
{
    private static readonly object Sync = new();

    /// <summary>Full path of the log file for a save folder.</summary>
    public static string PathFor(string saveDir) =>
        Path.Combine(saveDir, ".backups", "editor-log.txt");

    /// <summary>Append one timestamped line. Never throws.</summary>
    public static void Record(string saveDir, string message)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(saveDir) || string.IsNullOrWhiteSpace(message)) return;
            string path = PathFor(saveDir);
            lock (Sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // The audit trail is best-effort; never let it break an edit.
        }
    }
}