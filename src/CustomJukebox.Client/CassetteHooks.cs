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
/// The raid world is torn down when the player leaves or dies. The stamp on the
/// recorder is the only surviving state, so nothing else is carried over.
/// </summary>
[HarmonyPatch(typeof(GameWorld), "OnDestroy")]
internal static class RaidEndCassetteHook
{
    [HarmonyPrefix]
    private static void Prefix() => CassetteBay.Reset();
}

[HarmonyPatch(typeof(GameWorld), "Dispose")]
internal static class RaidDisposeCassetteHook
{
    [HarmonyPrefix]
    private static void Prefix() => CassetteBay.Reset();
}
