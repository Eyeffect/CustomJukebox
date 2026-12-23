using System;

using EFT.InventoryLogic;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// A mod tape has no world model of its own: it is made from an audio file, so
/// its template is a clone of a vanilla tape and points at that tape's bundle. A
/// raid only loads the bundles of the items it starts with, and a tape that
/// travelled inside a recorder has no item of its own, so the hands controller's
/// attempt to instantiate the tape throws and the play animation - and the audio
/// with it - never starts.
///
/// <see cref="TapeModel"/> asks the raid for that bundle while the recorder panel
/// is open. Once it is loaded the vanilla path runs unchanged and the tape shows
/// in the hands animation. Until then the object is skipped, which keeps the
/// hands controller in a working state instead of aborting its setup.
/// </summary>
[HarmonyPatch(typeof(EFT.Player.RecorderHandsController), "SetTapeObject")]
internal static class RecorderHandsTapeObjectHook
{
    [HarmonyPrefix]
    private static bool Prefix(Item tapeItem)
    {
        try
        {
            if (!ModTape.IsModTape(tapeItem))
            {
                return true;
            }

            var tapeId = ModTape.TapeId(tapeItem);

            if (TapeModel.VanillaFailed)
            {
                // The bundle is here; the vanilla setup itself threw for this
                // tape earlier in the scene. Running it again would throw again.
                Diag.Once(
                    $"[Jukebox] tape {CassetteBay.Short(tapeId)}: the hands setup already failed " +
                    "in this scene, the hands object stays skipped");
                return false;
            }

            if (TapeModel.IsLoaded(tapeItem))
            {
                Diag.Once(
                    $"[Jukebox] tape {CassetteBay.Short(tapeId)} has a model: " +
                    "the hands object is built");
                return true;
            }

            // Not loaded yet: ask for it now so the next attempt has a model,
            // and keep this one from aborting the hands setup.
            TapeModel.Preload(tapeItem);
            Diag.Once(
                $"[Jukebox] tape {CassetteBay.Short(tapeId)} has no model: " +
                "the hands object is skipped");
            return false;
        }
        catch
        {
            // A mod tape is the case this hook exists for: when the check itself
            // fails, keep the object out rather than run into the same throw.
            return false;
        }
    }

    /// <summary>
    /// The vanilla setup can still throw for a reason other than the bundle
    /// (a pool that was never registered, for instance). Letting that escape
    /// aborts the whole hands setup, which is what left the player's mouse look
    /// throwing every frame. The exception is swallowed and the tape stays
    /// skipped for the rest of the scene.
    /// </summary>
    /// <summary>
    /// The hands tape model is built by the vanilla setup. Label it here as the
    /// fallback path when it did not come through the objects factory. The log
    /// line confirms from the BepInEx log that this hook fires in game.
    /// </summary>
    [HarmonyPostfix]
    private static void Postfix(EFT.Player.RecorderHandsController __instance, Item tapeItem, bool __runOriginal)
    {
        try
        {
            if (!ModTape.IsModTape(tapeItem))
            {
                return;
            }

            Diag.Once("[Jukebox] label hook: RecorderHandsController.SetTapeObject fired for a mod tape");

            if (!__runOriginal || __instance == null)
            {
                return;
            }

            var model = __instance._tapeObject;
            if (model != null)
            {
                LabelTexture.Apply(tapeItem, model, "SetTapeObject");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] label hook SetTapeObject failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [HarmonyFinalizer]
    private static Exception Finalizer(Exception __exception, Item tapeItem)
    {
        if (__exception == null)
        {
            return null;
        }

        try
        {
            if (ModTape.IsModTape(tapeItem))
            {
                TapeModel.NoteVanillaFailure(ModTape.TapeId(tapeItem));
                return null;
            }
        }
        catch
        {
            // Fall through: the game's own error is reported as it was.
        }

        return __exception;
    }
}
