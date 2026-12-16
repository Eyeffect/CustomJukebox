using System;
using System.Collections.Concurrent;

using EFT.UI;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// De-duplicated logging so a repeated UI event does not flood the log.
/// </summary>
internal static class Diag
{
    /// <summary>
    /// Names this build in the log. BepInEx keeps one log file per install and
    /// rewrites it on some launches, so a test can end up looking as if the mod
    /// never ran; this line says which build wrote the rest of the file.
    /// </summary>
    internal const string Build = "1.2.7-play2";

    /// <summary>
    /// A log of our own, appended across launches. BepInEx rewrites its log when
    /// the game starts, which loses the session that was just played and made a
    /// drop report impossible to confirm after the fact.
    /// </summary>
    private const long MaxLogBytes = 4L * 1024L * 1024L;

    private static readonly object LogGate = new();

    private static System.IO.StreamWriter _log;
    private static bool _logOpened;

    /// <summary>
    /// Messages already written. This is filled from the main thread, from the
    /// watchdog and from the tape-state reporter at the same time, so it has to
    /// be thread safe: a plain HashSet written by two threads at once can
    /// corrupt its own buckets and throw inside the log call it was serving.
    /// </summary>
    private static readonly ConcurrentDictionary<string, byte> Seen = new(StringComparer.Ordinal);

    /// <summary>
    /// A long session with many distinct messages must not grow this forever.
    /// Clearing repeats a few messages once, which is cheaper than a log store
    /// that keeps every line a 30 hour session ever wrote.
    /// </summary>
    private const int SeenLimit = 4096;

    /// <summary>
    /// What the main thread is doing right now. Written before each per-frame
    /// step and read by <see cref="Watchdog"/>, which runs on its own thread:
    /// if the game stops answering, the last value names the step it stopped in.
    /// </summary>
    private static volatile string _stage = "idle";

    internal static string Stage
    {
        get => _stage;
        set => _stage = value;
    }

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

    internal static void Always(string message) => Write("INFO", message);

    internal static void Warn(string message) => Write("WARN", message);

    private static float _dragTime = -1000f;

    /// <summary>
    /// A drag endpoint on a mod tape. The player moves tapes around the stash
    /// all the time, so this is throttled to one line a second; what it is for
    /// is telling "no drop ever reached the mod" apart from "the drop was seen
    /// and refused", which the old log could not.
    /// </summary>
    internal static void Drag(string message)
    {
        var now = UnityEngine.Time.unscaledTime;
        if (now - _dragTime < 1f)
        {
            return;
        }

        _dragTime = now;
        Write("INFO", message);
    }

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
/// A background tick that keeps writing while the game's main thread is stuck.
/// A frozen game produces no log output, which makes the freeze impossible to
/// attribute afterwards; this thread does not need the main thread to run.
/// </summary>
internal static class Watchdog
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    private static bool _started;

    internal static void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;

        try
        {
            var thread = new System.Threading.Thread(Loop)
            {
                IsBackground = true,
                Name = "CustomJukebox watchdog"
            };

            thread.Start();
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] watchdog not started: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Loop()
    {
        while (true)
        {
            try
            {
                System.Threading.Thread.Sleep(Interval);
                Diag.Always($"[Jukebox] heartbeat: main thread in '{Diag.Stage}'");
            }
            catch
            {
                // A logging failure must not end the watch.
            }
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
