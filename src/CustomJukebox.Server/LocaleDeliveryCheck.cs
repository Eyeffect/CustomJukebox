using System;
using System.Collections.Generic;
using System.Linq;

using HarmonyLib;

using SPTarkov.Server.Core.Services.Locales;

namespace CustomJukebox.Server;

/// <summary>
/// The tape name, description, transcript and subtitle keys are injected into
/// LocaleTable.Global through lazy transformers. This checks the dictionary that
/// is actually handed to the game, so a client-side "missing text" report can be
/// told apart from a delivery problem without guessing.
/// </summary>
[HarmonyPatch(typeof(LocaleService), nameof(LocaleService.GetLocaleDb))]
internal static class LocaleDeliveryCheck
{
    private static bool _logged;

    [HarmonyPostfix]
    private static void Postfix(string language, ref Dictionary<string, string> __result)
    {
        if (_logged || __result == null)
        {
            return;
        }

        var tapeId = JukeboxTapeIds.Snapshot.FirstOrDefault();
        if (string.IsNullOrEmpty(tapeId))
        {
            return;
        }

        _logged = true;

        try
        {
            var nameKey = tapeId + " Name";
            var descriptionKey = tapeId + " Description";
            var transcriptKey = "TapesText/" + JukeboxConst.TapeIdPrefix + tapeId;
            var subtitlesKey = "TapesSubs/" + JukeboxConst.TapeIdPrefix + tapeId;

            var nameOk = __result.ContainsKey(nameKey);
            var descriptionOk = __result.ContainsKey(descriptionKey);
            var transcriptOk = __result.ContainsKey(transcriptKey);

            JukeboxTapeIds.Log?.Info(
                $"[CustomJukebox] served locale '{language}': entries={__result.Count} " +
                $"name={nameOk} description={descriptionOk} transcript={transcriptOk} " +
                $"transcriptLen={(transcriptOk ? __result[transcriptKey].Length : 0)} " +
                $"subtitles={__result.ContainsKey(subtitlesKey)}");
        }
        catch (Exception ex)
        {
            JukeboxTapeIds.Log?.Warning($"[CustomJukebox] locale delivery check failed: {ex.Message}");
        }
    }
}
