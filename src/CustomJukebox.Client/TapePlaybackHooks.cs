using System;

using EFT;
using EFT.InventoryLogic;
using EFT.UI;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// Decode triggers. Audio is decoded on demand, so these hooks make sure the
/// clip is already being built while the player is still busy: inserting a tape,
/// opening the recorder panel, or pressing play. Each hook is a prefix with no
/// return value, so vanilla behaviour is untouched.
/// </summary>
/// <summary>
/// The stash recorder panel is opened with the tape that is currently inside;
/// decode it before the player clicks play. Showing another tape also ends the
/// previous tape's study operation, which the vanilla panel leaves running.
/// </summary>
[HarmonyPatch(typeof(RecorderPanel), "Show")]
internal static class RecorderPanelShowDecodeHook
{
    [HarmonyPrefix]
    private static void Prefix(RecorderPanel __instance, ref TapeItem tape, InventoryController inventoryController, bool enabled)
    {
        RecorderStudyGuard.BeforeShow(__instance, tape);

        // A raid panel is built from the recorder controller's inserted-tape
        // map. If that map was missing when the handler was built, the panel
        // opens with no active tape and every play control disabled; seat the
        // stamped recorder before the panel reads the argument.
        if (tape == null && inventoryController != null && RaidDeck.InRaid(inventoryController))
        {
            var seated = CassetteBay.SeatCarried(inventoryController);
            if (seated != null)
            {
                tape = seated;
            }
        }

        DecodeRequest.Request(tape, true);
    }
}

/// <summary>
/// Stash playback entry point. Decoding here is the last chance before the game
/// asks for the clip, and it also marks the tape as the playing one.
/// </summary>
[HarmonyPatch(typeof(UiRecorderController), nameof(UiRecorderController.PlayTape))]
internal static class UiRecorderPlayHook
{
    [HarmonyPrefix]
    private static void Prefix(TapeItem tape)
    {
        DecodeRequest.Request(tape, true);

        if (tape != null)
        {
            TrackCache.NotePlaying(tape.TapeId);
        }
    }
}

[HarmonyPatch(typeof(UiRecorderController), nameof(UiRecorderController.StopTape))]
internal static class UiRecorderStopHook
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        RecorderPause.OnStopTape();
        TrackCache.NoteStopped();
    }
}

internal static class DecodeRequest
{
    internal static void Request(TapeItem tape, bool synchronous = false)
    {
        try
        {
            if (tape == null || !ModTape.IsModName(tape.TapeId))
            {
                return;
            }

            if (synchronous)
            {
                TrackCache.DecodeNow(tape.TapeId, "playback");
            }
            else
            {
                TrackCache.RequestDecode(tape.TapeId, true);
            }
        }
        catch
        {
            // A decode hint must never break the recorder.
        }
    }
}
