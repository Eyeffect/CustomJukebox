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

            if (TapeModel.IsLoaded(tapeItem))
            {
                Diag.Once(
                    $"[Jukebox] tape {CassetteBay.Short(ModTape.TapeId(tapeItem))} has a model: " +
                    "the hands object is built");
                return true;
            }

            // Not loaded yet: ask for it now so the next attempt has a model,
            // and keep this one from aborting the hands setup.
            TapeModel.Preload(tapeItem);
            Diag.Once(
                $"[Jukebox] tape {CassetteBay.Short(ModTape.TapeId(tapeItem))} has no model yet: " +
                "the hands object is skipped");
            return false;
        }
        catch
        {
            return true;
        }
    }
}
