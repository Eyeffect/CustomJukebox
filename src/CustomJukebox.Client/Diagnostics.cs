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
            TrackCache.Log?.LogInfo(message);
        }
    }

    internal static void Always(string message) => TrackCache.Log?.LogInfo(message);

    internal static void Warn(string message) => TrackCache.Log?.LogWarning(message);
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
