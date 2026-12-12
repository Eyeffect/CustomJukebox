using System;
using System.Collections.Generic;

using EFT;
using EFT.InventoryLogic;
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

    /// <summary>Short state string for a study operation, safe against a released wrapper.</summary>
    internal static string Describe(StudyItemBaseOperation operation)
    {
        if (operation == null)
        {
            return "<null>";
        }

        try
        {
            return $"{operation.CurrentState}";
        }
        catch
        {
            return "<released>";
        }
    }
}

/// <summary>
/// The stash / raid "Play" interaction on a tape is handled by the inventory
/// controller, not by UiRecorderController, so this is the entry point that
/// actually runs when the player clicks Play.
/// </summary>
[HarmonyPatch(typeof(EFT.Player.PlayerOwnerInventoryController), "PlayTape")]
internal static class InventoryPlayTapeDiag
{
    [HarmonyPrefix]
    private static void Prefix(TapeItem tape, RecorderItem recorder)
    {
        try
        {
            if (tape == null)
            {
                // The inventory controller calls this with no tape while the
                // recorder panel closes. It is expected, so report it once
                // instead of writing a warning on every close.
                Diag.Once("[Jukebox] inventory.PlayTape called with a null tape (expected while the panel closes)");
                return;
            }

            Diag.Always(
                $"[Jukebox] inventory.PlayTape tapeId={tape.TapeId} " +
                $"subtitlesKey={tape.Subtitles} transcriptKey={tape.TranscriptText} " +
                $"recorder={(recorder != null ? recorder.Id.ToString() : "<none>")} " +
                $"template={(tape.Template != null ? tape.Template.ToString() : "<null>")}");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] inventory.PlayTape diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// The stash tape player window. Its state tells us whether the game considers
/// the tape playable at all (enabled), and whether a clip was actually wired up.
/// </summary>
[HarmonyPatch(typeof(RecorderPanel), "Show")]
internal static class RecorderPanelShowDiag
{
    [HarmonyPrefix]
    private static void Prefix(TapeItem tape, InventoryController inventoryController, bool enabled)
    {
        try
        {
            Diag.Always(
                $"[Jukebox] RecorderPanel.Show tapeId={tape?.TapeId ?? "<null>"} enabled={enabled} " +
                $"controller={(inventoryController != null ? inventoryController.GetType().Name : "<null>")}");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] RecorderPanel.Show diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

[HarmonyPatch(typeof(RecorderPanel), "PlayTape")]
internal static class RecorderPanelPlayDiag
{
    [HarmonyPostfix]
    private static void Postfix(RecorderPanel __instance)
    {
        try
        {
            RecorderStudyGuard.Remember(__instance);

            var clip = __instance._clip;
            var operation = __instance._operation;
            Diag.Always(
                $"[Jukebox] RecorderPanel.PlayTape clip={(clip != null ? clip.name : "<null>")} " +
                $"operation={Diag.Describe(operation)}");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] RecorderPanel.PlayTape diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

[HarmonyPatch(typeof(RecorderPanel), "PlaySound")]
internal static class RecorderPanelSoundDiag
{
    [HarmonyPrefix]
    private static void Prefix(RecorderPanel __instance)
    {
        try
        {
            var clip = __instance._clip;
            var source = __instance._audioSource;
            Diag.Always(
                $"[Jukebox] RecorderPanel.PlaySound clip={(clip != null ? clip.name : "<null>")} " +
                $"length={(clip != null ? clip.length : 0f):0.00}s " +
                $"sourceClip={(source != null && source.clip != null ? source.clip.name : "<null>")}");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] RecorderPanel.PlaySound diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// Vanilla logs "Empty _formatTemplate in LocalizedText" when a key resolves to
/// an empty string. Logging the key itself shows which text is missing.
/// </summary>
[HarmonyPatch(typeof(LocalizedText), "UpdateLocale")]
internal static class LocalizedTextDiag
{
    [HarmonyPostfix]
    private static void Postfix(LocalizedText __instance)
    {
        try
        {
            if (!string.IsNullOrEmpty(__instance._formatTemplate))
            {
                return;
            }

            var key = __instance.LocalizationKey;
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            Diag.Once($"[Jukebox] locale miss: '{key}' resolved to an empty string");
        }
        catch
        {
            // Diagnostics must never break the UI.
        }
    }
}

/// <summary>
/// Text shown in the tape window comes from the tape item description, which
/// the game builds from the template's transcript locale key.
/// </summary>
[HarmonyPatch(typeof(TapeItem), nameof(TapeItem.GetDescription))]
internal static class TapeDescriptionDiag
{
    [HarmonyPostfix]
    private static void Postfix(TapeItem __instance, ref string __result, bool completed)
    {
        try
        {
            var tapeId = __instance?.TapeId;
            if (tapeId == null || !tapeId.StartsWith(SharedIds.TapePrefix, StringComparison.Ordinal))
            {
                return;
            }

            var text = __result ?? string.Empty;
            var preview = text.Length > 100 ? text.Substring(0, 100) + "..." : text;
            Diag.Once(
                $"[Jukebox] GetDescription tapeId={tapeId} completed={completed} " +
                $"length={text.Length} text='{preview}'");
        }
        catch
        {
            // Diagnostics must never break item tooltips.
        }
    }
}
