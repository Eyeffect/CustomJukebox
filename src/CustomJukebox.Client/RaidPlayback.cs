using System;

using CommonAssets.Scripts.Audio;

using EFT;
using EFT.InventoryLogic;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// Remembers the tape the game itself just started playing in a raid. The stash
/// fallback uses this to stay quiet: without it the tape was started twice and
/// the two copies played over each other.
/// </summary>
internal static class RaidAudioMark
{
    private const float Window = 15f;

    private static string _tapeId;

    private static float _time = -1000f;

    internal static void Note(string tapeId)
    {
        _tapeId = tapeId;
        _time = UnityEngine.Time.time;
    }

    internal static bool PlayingNow(string tapeId)
    {
        if (string.IsNullOrEmpty(tapeId) || !string.Equals(_tapeId, tapeId, StringComparison.Ordinal))
        {
            return false;
        }

        return UnityEngine.Time.time - _time < Window;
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
            RaidAudioMark.Note(tape.TapeId);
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
