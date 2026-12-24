using System;
using System.Collections.Concurrent;

using EFT.UI;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// Release logging: warnings only, copied to the mod's own log file. Normal
/// operation writes nothing. Trace calls describe normal operation and are
/// compiled out unless the build defines CUSTOMJUKEBOX_TRACE.
/// </summary>
internal static class Diag
{
    /// <summary>Names this build in the log header and in the trace build marker.</summary>
    internal const string Build = "1.3.2";

    /// <summary>
    /// A log of our own, appended across launches. BepInEx rewrites its log when
    /// the game starts, which would lose a warning from the session just played.
    /// </summary>
    private const long MaxLogBytes = 4L * 1024L * 1024L;

    private static readonly object LogGate = new();

    private static System.IO.StreamWriter _log;
    private static bool _logOpened;

    /// <summary>
    /// Messages already written. Filled from several threads at once, so it has
    /// to be thread safe. Used only when tracing is compiled in.
    /// </summary>
    private static readonly ConcurrentDictionary<string, byte> Seen = new(StringComparer.Ordinal);

    /// <summary>
    /// A long session with many distinct messages must not grow this forever.
    /// Clearing repeats a few messages once, which is cheaper than a log store
    /// that keeps every line a 30 hour session ever wrote.
    /// </summary>
    private const int SeenLimit = 4096;

    /// <summary>Trace: one line per distinct message. Compiled out in release builds.</summary>
    [System.Diagnostics.Conditional("CUSTOMJUKEBOX_TRACE")]
    internal static void Once(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        if (Seen.Count >= SeenLimit)
        {
            Seen.Clear();
        }

        if (Seen.TryAdd(message, 0))
        {
            Write("INFO", message);
        }
    }

    /// <summary>Trace: one line every time. Compiled out in release builds.</summary>
    [System.Diagnostics.Conditional("CUSTOMJUKEBOX_TRACE")]
    internal static void Always(string message) => Write("INFO", message);

    /// <summary>Trace: a throttled drag endpoint. Compiled out in release builds.</summary>
    [System.Diagnostics.Conditional("CUSTOMJUKEBOX_TRACE")]
    internal static void Drag(string message) => Write("INFO", message);

    internal static void Warn(string message) => Write("WARN", message);

    private static void Write(string level, string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        try
        {
            if (string.Equals(level, "WARN", StringComparison.Ordinal))
            {
                TrackCache.Log?.LogWarning(message);
            }
            else
            {
                TrackCache.Log?.LogInfo(message);
            }
        }
        catch
        {
            // BepInEx closing its log must not stop the mod.
        }

        WriteFile(level, message);
    }

    /// <summary>Appends one line to the mod's own log and flushes it at once.</summary>
    private static void WriteFile(string level, string message)
    {
        try
        {
            lock (LogGate)
            {
                var writer = Log();
                if (writer == null)
                {
                    return;
                }

                writer.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {level,-4} {message}");
            }
        }
        catch
        {
            // A failed log write must never reach the caller.
        }
    }

    private static System.IO.StreamWriter Log()
    {
        if (_logOpened)
        {
            return _log;
        }

        _logOpened = true;

        try
        {
            var folder = System.IO.Path.Combine(BepInEx.Paths.PluginPath, "CustomJukebox");
            System.IO.Directory.CreateDirectory(folder);

            var path = System.IO.Path.Combine(folder, "jukebox-client.log");
            var file = new System.IO.FileInfo(path);
            if (file.Exists && file.Length > MaxLogBytes)
            {
                var previous = System.IO.Path.Combine(folder, "jukebox-client.previous.log");
                System.IO.File.Delete(previous);
                System.IO.File.Move(path, previous);
            }

            var stream = new System.IO.FileStream(
                path,
                System.IO.FileMode.Append,
                System.IO.FileAccess.Write,
                System.IO.FileShare.ReadWrite);

            _log = new System.IO.StreamWriter(stream) { AutoFlush = true };
            _log.WriteLine($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} custom jukebox {Build} ====");
            return _log;
        }
        catch
        {
            _log = null;
            return null;
        }
    }
}

/// <summary>
/// The stash tape player. Its play call is where the study guard takes its cue,
/// so this patch stays for that call and not for logging.
/// </summary>
[HarmonyPatch(typeof(RecorderPanel), "PlayTape")]
internal static class RecorderPanelPlayDiag
{
    [HarmonyPostfix]
    private static void Postfix(RecorderPanel __instance)
    {
        try
        {
            RecorderStudyGuard.Remember(__instance);
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] recorder play hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
