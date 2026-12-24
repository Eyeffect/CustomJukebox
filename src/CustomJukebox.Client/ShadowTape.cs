using System;

using EFT.InventoryLogic;

namespace CustomJukebox.Client;

/// <summary>
/// A mod tape is an ordinary item. The recorder, however, only accepts tape
/// items, and the game builds those as quest objects. So the mod makes a
/// stand-in tape for the recorder: a <see cref="TapeItem"/> that is not part of
/// any inventory, built from the real template and the track id. It lives only
/// while the recorder shows or plays it, so the game never stores it and never
/// treats it as a quest object.
/// </summary>
internal static class ShadowTape
{
    private static string _lastReport;

    /// <summary>Builds a stand-in tape, or null on failure.</summary>
    internal static TapeItem Build(ItemTemplate source, string tapeId, string id)
    {
        if (source == null || string.IsNullOrEmpty(tapeId))
        {
            return null;
        }

        try
        {
            var template = new TapeItemTemplate
            {
                // The game looks up subtitle data and audio by the template id.
                // Without it the recorder logs "Cant find tape subtitle data" and
                // plays nothing, so the stand-in reuses the real template id.
                _id = source._id,
                ParentId = source.ParentId,
                Name = source.Name,
                ShortName = source.ShortName,
                Description = source.Description,
                Weight = source.Weight,
                Width = Math.Max(1, source.Width),
                Height = Math.Max(1, source.Height),
                StackMaxSize = 1,
                QuestItem = false,
                Prefab = source.Prefab,
                UsePrefab = source.UsePrefab,
                ItemSound = source.ItemSound,
                ExamineExperience = source.ExamineExperience,
                ExaminedByDefault = true,
                BackgroundColor = source.BackgroundColor,
                TapeId = tapeId,
                Subtitles = "TapesSubs/" + tapeId,
                TranscriptText = "TapesText/" + tapeId
            };

            var tape = new TapeItem(string.IsNullOrEmpty(id) ? tapeId : id, template);

            Report($"ok id={tape.Id} tapeId={tape.TapeId} name='{template.Name}'");

            return tape;
        }
        catch (Exception ex)
        {
            Report($"failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void Report(string text)
    {
        if (_lastReport == text)
        {
            return;
        }

        _lastReport = text;
        Diag.Always($"[SPTapes] shadow tape {text}");
    }
}
