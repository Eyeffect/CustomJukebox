using System;

using EFT;
using EFT.InventoryLogic;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>Captures the game's item factory, the only way to rebuild a tape.</summary>
[HarmonyPatch(typeof(ItemFactory), MethodType.Constructor, new[] { typeof(JsonType.ItemTemplates) })]
internal static class ItemFactoryCaptureHook
{
    [HarmonyPostfix]
    private static void Postfix(ItemFactory __instance) => TapeFactory.Capture(__instance);
}

/// <summary>
/// The recorder handler is built when the deck is brought up. A recorder that
/// already carries a tape has to be re-seated here so the deck is not empty.
/// </summary>
[HarmonyPatch(typeof(PlayerRecorderController), nameof(PlayerRecorderController.CreateRecorderHandler))]
internal static class RecorderHandlerCassetteHook
{
    [HarmonyPrefix]
    private static void Prefix(PlayerRecorderController __instance, RecorderItem recorder)
    {
        try
        {
            CassetteBay.Prepare(__instance, recorder);
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] recorder handler hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>The recorder list is built when the panel opens; keep the controller.</summary>
[HarmonyPatch(typeof(PlayerRecorderController), "FindTapes", new Type[0])]
internal static class RecorderListCassetteHook
{
    [HarmonyPostfix]
    private static void Postfix(PlayerRecorderController __instance) => CassetteBay.Register(__instance);
}

/// <summary>Playback proves the controller is live; pick it up if it is new.</summary>
[HarmonyPatch(typeof(PlayerRecorderController), nameof(PlayerRecorderController.StartPlayingAudioClip))]
internal static class RecorderPlayCassetteHook
{
    [HarmonyPrefix]
    private static void Prefix(PlayerRecorderController __instance) => CassetteBay.Register(__instance);
}

/// <summary>
/// In a raid a tape is not inserted into a deck, it is streamed through the
/// equipped recorder from the inventory controller. The tape leaves the
/// inventory here instead; the game reports the stop with a play and no tape.
///
/// The patch has to name <see cref="EFT.Player.PlayerOwnerInventoryController"/>:
/// it overrides the base method and the base one is inlined into it, so a patch
/// on <see cref="InventoryController"/> is applied and then never runs.
/// </summary>
[HarmonyPatch(typeof(EFT.Player.PlayerOwnerInventoryController), "PlayTape")]
internal static class RaidPlayTapeHook
{
    [HarmonyPostfix]
    private static void Postfix(
        EFT.Player.PlayerOwnerInventoryController __instance,
        TapeItem tape,
        RecorderItem recorder)
    {
        try
        {
            RaidDeck.SetPlaying(__instance, tape, recorder);
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] raid play hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// The raid world is torn down when the player leaves or dies. The stamp on the
/// recorder is the only surviving state, so nothing else is carried over.
/// </summary>
[HarmonyPatch(typeof(GameWorld), "OnDestroy")]
internal static class RaidEndCassetteHook
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        CassetteBay.Reset();
        RaidDeck.Reset();
    }
}

[HarmonyPatch(typeof(GameWorld), "Dispose")]
internal static class RaidDisposeCassetteHook
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        CassetteBay.Reset();
        RaidDeck.Reset();
    }
}
