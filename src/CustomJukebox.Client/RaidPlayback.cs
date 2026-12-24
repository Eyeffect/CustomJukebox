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
///
/// This is also the last place a raid play is seen. The recorder panel and the
/// drop both go through <c>PlayTape</c>, but the recorder's own play button
/// replays the tape it has in hand without it: at the end of a raid a double
/// click started the last tape again and nothing was taken out of the inventory.
/// Every started tape counts as a play here, so the deck follows the audio.
/// </summary>
[HarmonyPatch(typeof(EFT.Player.PlayerInventoryController), "PlayTapeAudio")]
internal static class RaidInventoryAudioDiag
{
    [HarmonyPrefix]
    private static void Prefix(
        EFT.Player.PlayerInventoryController __instance,
        TapeItem tape,
        RecorderItem recorder)
    {
        try
        {
            RecorderPause.OnPlayAudio(__instance, tape, recorder);

            if (tape == null || !ModTape.IsModTape(tape))
            {
                return;
            }

            TrackCache.RequestDecode(tape.TapeId, true);
            TrackCache.NotePlaying(tape.TapeId);
            TrackCache.TryGet(tape.TapeId, out var clip);
            RaidAudioMark.Note(tape.TapeId);

            // The deck moves the tape on its next pass, after this call has
            // returned, so the audio path never sees the item move underneath it.
            RaidDeck.SetPlaying(__instance, tape, recorder);

            Diag.Always(
                $"[SPTapes] PlayerInventoryController.PlayTapeAudio tapeId={tape.TapeId} " +
                $"cached={(clip != null)} clipLength={(clip != null ? clip.length : 0f):F2}s " +
                $"recorder={(recorder != null ? recorder.Id.ToString() : "<none>")}");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] PlayTapeAudio diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
