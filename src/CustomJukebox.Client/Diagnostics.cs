using System;
using System.Collections.Generic;

using EFT.UI;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// De-duplicated logging so a repeated UI event does not flood the log.
/// </summary>
internal static class Diag
{
    private static readonly HashSet<string> Seen = new(StringComparer.Ordinal);

    internal static void Once(string message)
    {
        if (Seen.Add(message))
        {
            TrackCache.Log?.LogInfo(message);
        }
    }

    internal static void Always(string message) => TrackCache.Log?.LogInfo(message);

    internal static void Warn(string message) => TrackCache.Log?.LogWarning(message);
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
