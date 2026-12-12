using System;

using CommonAssets.Scripts.Audio;

using EFT;
using EFT.InventoryLogic;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// Audio for the recorder inside a raid is started here, not in UiRecorderController
/// (that one only runs in the stash screen). The log line separates the cases:
/// "clip" means the game resolved audio, "none" means the tape is configured but
/// the collection has nothing to play.
/// </summary>
[HarmonyPatch(typeof(PlayerRecorderController), "StartPlayingAudioClip")]
internal static class RaidPlaybackDiag
{
    [HarmonyPrefix]
    private static void Prefix(TapeItem tape, RecorderItem recorder)
    {
        try
        {
            if (tape == null || !ModTape.IsModTape(tape))
            {
                return;
            }

            TrackCache.NotePlaying(tape.TapeId);
            TrackCache.DecodeNow(tape.TapeId, "raid playback");

            TrackCache.TryGet(tape.TapeId, out var clip);
            var collection = AudioTapesCollection._instance;

            var listed = false;
            var count = -1;
            try
            {
                if (collection != null && collection._clips != null)
                {
                    count = collection._clips.Count;
                    foreach (var existing in collection._clips)
                    {
                        if (existing != null && existing.name == tape.TapeId)
                        {
                            listed = true;
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Diagnostic only.
            }

            Diag.Always(
                $"[Jukebox] raid StartPlayingAudioClip tapeId={tape.TapeId} " +
                $"cached={(clip != null)} singleton={(collection != null)} " +
                $"listed={listed} clips={count} " +
                $"recorder={(recorder != null ? recorder.Id.ToString() : "<none>")}");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] raid audio diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// The raid panel is handed the tape name and its duration once the game has
/// resolved a clip. A zero duration means it resolved nothing.
/// </summary>
[HarmonyPatch(typeof(global::UI.RecorderRaidPanel), nameof(global::UI.RecorderRaidPanel.SetTape))]
internal static class RaidTapePanelDiag
{
    [HarmonyPrefix]
    private static void Prefix(string tapeName, float duration)
    {
        try
        {
            Diag.Always($"[Jukebox] raid panel SetTape name='{tapeName}' duration={duration:F2}s");
        }
        catch
        {
            // Diagnostic only.
        }
    }
}

/// <summary>
/// Inventory-level audio entry point used by the hands controller. Present in
/// both the stash and the raid controller, so the log proves which one ran.
/// </summary>
[HarmonyPatch(typeof(EFT.Player.PlayerInventoryController), "PlayTapeAudio")]
internal static class RaidInventoryAudioDiag
{
    [HarmonyPrefix]
    private static void Prefix(TapeItem tape, RecorderItem recorder)
    {
        try
        {
            if (tape == null || !ModTape.IsModTape(tape))
            {
                return;
            }

            TrackCache.RequestDecode(tape.TapeId, true);
            TrackCache.TryGet(tape.TapeId, out var clip);
            Diag.Always(
                $"[Jukebox] PlayerInventoryController.PlayTapeAudio tapeId={tape.TapeId} " +
                $"cached={(clip != null)} clipLength={(clip != null ? clip.length : 0f):F2}s " +
                $"recorder={(recorder != null ? recorder.Id.ToString() : "<none>")}");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] PlayTapeAudio diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
