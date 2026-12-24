using System;

using EFT;
using EFT.InventoryLogic;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// The recorder's tag is what the game shows as the item name. A recorder
/// stamped by an older build carries the raw key in that tag, so the key would
/// be drawn as its name. This runs before the inventory screen builds its item
/// views and rewrites such a stamp as the track name.
/// </summary>
[HarmonyPatch(typeof(EFT.UI.InventoryScreen), "Show", new[]
{
    typeof(EFT.HealthSystem.IHealthController),
    typeof(InventoryController),
    typeof(EFT.Quests.QuestController),
    typeof(EFT.Achievements.AchievementsController),
    typeof(EFT.Prestige.PrestigeController),
    typeof(CompoundItem),
    typeof(EFT.UI.EInventoryTab),
    typeof(EFT.IEftSession),
    typeof(ItemContext),
    typeof(bool)
})]
internal static class InventoryScreenStampHook
{
    [HarmonyPrefix]
    private static void Prefix(InventoryController controller)
    {
        try
        {
            CassetteBay.UpgradeStamps(controller);
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] inventory stamp hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// The end of a raid tears the recorder down, and that teardown reports a stop
/// through <c>PlayTape</c>. A stop at that moment is not the player ejecting the
/// tape: without this the recorder was emptied on the way out and the tape left
/// the profile, which is why neither the stamp reached the stash nor the tape
/// came back in the next raid.
/// </summary>
[HarmonyPatch(typeof(EFT.Player), nameof(EFT.Player.OnGameSessionEnd))]
internal static class PlayerSessionEndHook
{
    [HarmonyPrefix]
    private static void Prefix() => ForgetScene();

    /// <summary>
    /// Everything the mod holds is scoped to the raid that is ending: the
    /// recorder controllers, the recorder panel and the tape collection. The
    /// collection is a destroyed ScriptableObject once the scene is gone, and
    /// reading its clip list then reads freed memory, which is how a scene
    /// transition turns into a freeze. Nothing here is needed after the raid.
    /// </summary>
    internal static void ForgetScene()
    {
        RecorderPause.Clear("raid end");
        RaidDeck.NoteRaidEnding();
        CassetteBay.ForgetSessions();
        RecorderStudyGuard.Forget();
        TapeModel.ForgetScene();
        LabelTexture.ForgetScene();
        TrackCache.ForgetScene();
    }
}

[HarmonyPatch(typeof(EFT.LocalPlayer), nameof(EFT.LocalPlayer.OnGameSessionEnd))]
internal static class LocalPlayerSessionEndHook
{
    [HarmonyPrefix]
    private static void Prefix() => PlayerSessionEndHook.ForgetScene();
}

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
            Diag.Once($"[SPTapes] recorder handler hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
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
            if (RaidDeck.InRaid(__instance))
            {
                RecorderPause.OnPlayTapeSignal(__instance, tape, recorder);
            }

            RaidDeck.SetPlaying(__instance, tape, recorder);

            // The game inserts the tape and starts the audio several seconds
            // later. The clip has to be decoded by then: the recorder resolves
            // it once, so a tape that is still decoding at that moment is
            // silently not played. The first drop of a session was silent
            // exactly this way, because nothing had asked for the clip before
            // the recorder did.
            TrackCache.RequestDecode(tape?.TapeId, true);
            TrackCache.NotePlaying(tape?.TapeId);
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] raid play hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

