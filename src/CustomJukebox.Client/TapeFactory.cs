using System;

using EFT;
using EFT.InventoryLogic;

namespace CustomJukebox.Client;

/// <summary>
/// Builds tape items for a track key. A tape that is inside a recorder has no
/// inventory item; it is rebuilt from the template when it is ejected, either
/// from the item that was detached on insert (same id, same object) or, after a
/// scene change, from the game's item factory.
/// </summary>
internal static class TapeFactory
{
    private static ItemFactory _factory;

    internal static void Capture(ItemFactory factory)
    {
        if (factory == null)
        {
            return;
        }

        _factory = factory;
        Diag.Once("[Jukebox] item factory captured");
    }

    internal static ItemTemplate Template(string trackKey)
    {
        try
        {
            var templates = _factory?.ItemTemplates;
            if (templates == null || string.IsNullOrEmpty(trackKey))
            {
                return null;
            }

            return templates.TryGetValue(new MongoID(trackKey), out var template) ? template : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Creates a normal inventory tape for a track key.</summary>
    internal static Item CreateTape(string trackKey)
    {
        try
        {
            if (_factory == null || Template(trackKey) == null)
            {
                Diag.Once($"[Jukebox] cannot build tape {Short(trackKey)}: item factory or template missing");
                return null;
            }

            var item = _factory.CreateItem(MongoID.Generate().ToString(), trackKey, null);
            if (item == null)
            {
                Diag.Once($"[Jukebox] item factory returned no item for tape {Short(trackKey)}");
            }

            return item;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] tape creation failed for {Short(trackKey)}: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Builds the recorder's stand-in tape for a track key.</summary>
    internal static TapeItem CreateShadow(string trackKey) =>
        CreateShadow(trackKey, MongoID.Generate().ToString());

    /// <summary>
    /// Builds the stand-in tape for a track key under a given item id. A tape
    /// dropped onto a recorder keeps its own id, so the deck pass that takes the
    /// real item out of the inventory finds it by the id the stand-in reports.
    /// </summary>
    internal static TapeItem CreateShadow(string trackKey, string id)
    {
        try
        {
            var template = Template(trackKey);
            if (template == null)
            {
                Diag.Once($"[Jukebox] cannot seat tape {Short(trackKey)}: template missing");
                return null;
            }

            var tape = ShadowTape.Build(
                template,
                SharedIds.TapePrefix + trackKey,
                string.IsNullOrEmpty(id) ? MongoID.Generate().ToString() : id);

            // The hands animation builds the tape's world model from its
            // template, and a raid does not have that bundle unless something
            // asks for it. Asking here, while the panel is still open, means
            // the model is there by the time the player presses play.
            TapeModel.Preload(tape);

            return tape;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] shadow tape failed for {Short(trackKey)}: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static string Short(string trackKey) =>
        string.IsNullOrEmpty(trackKey) || trackKey.Length <= 6 ? trackKey : trackKey.Substring(0, 6);
}
