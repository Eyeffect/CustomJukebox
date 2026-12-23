using System;

using BepInEx.Configuration;

using CommonAssets.Scripts.Audio;
using EFT.InventoryLogic;
using EFT.UI;

using HarmonyLib;

using UnityEngine;

namespace CustomJukebox.Client;

/// <summary>
/// The game resolves a tape's audio through
/// AudioTapesCollection.GetAudioClip(tape.TapeId). Returning our own clip for
/// mod tape ids is enough for the built-in recorder to play it in raid.
/// </summary>
[HarmonyPatch(typeof(AudioTapesCollection), nameof(AudioTapesCollection.GetAudioClip))]
internal static class AudioTapesCollectionPatch
{
    private static bool _loggedIntercept;

    [HarmonyPrefix]
    private static bool Prefix(string clipName, AudioTapesCollection __instance, ref AudioClip __result)
    {
        if (!_loggedIntercept)
        {
            _loggedIntercept = true;
            TrackCache.Log?.LogInfo($"[Jukebox] AudioTapesCollection.GetAudioClip intercepted (first call: '{clipName}')");
        }

        // The collection's own Load() is inlined into this method, so this is the
        // earliest reliable point at which _clips exists and can be extended.
        // __instance matters: the object the game asks for clips is not always the
        // static _instance, and a raid resolves tape audio from the real one.
        TrackCache.RegisterAllWithGame(__instance);

        if (string.IsNullOrEmpty(clipName) || !clipName.StartsWith(SharedIds.TapePrefix, StringComparison.Ordinal))
        {
            return true;
        }

        if (TrackCache.TryGet(clipName, out var clip) && clip != null)
        {
            Diag.Once($"[Jukebox] served {clipName} from the clip cache ({clip.length:F1}s)");
            __result = clip;
            return false;
        }

        // The recorder asks for a tape's clip exactly once, when it starts the
        // tape, and plays nothing when the answer is null. A tape that is still
        // decoding at that moment therefore has to be decoded here, on the
        // spot: it is the last chance, and waiting a moment beats a silent
        // recorder. The play hooks normally get the decode started early enough
        // for this never to run.
        if (TrackCache.DecodeNow(clipName, "the recorder"))
        {
            if (TrackCache.TryGet(clipName, out clip) && clip != null)
            {
                Diag.Always(
                    $"[Jukebox] decoded {clipName} for the recorder ({clip.length:F1}s)");
                __result = clip;
                return false;
            }
        }

        Diag.Once($"[Jukebox] {clipName} is still decoding; the recorder gets no clip and stays silent");
        return true;
    }
}

/// <summary>
/// Fallback + diagnostics. If the game ever resolves tape audio by another
/// route, the original PlayTape ends up with an empty AudioSource; this fills
/// it in so the tape still plays. Also logs what the recorder actually got,
/// which is the quickest way to diagnose a tape id mismatch.
/// </summary>
[HarmonyPatch(typeof(UiRecorderController), "PlayTape")]
internal static class PlayTapeDiagnostics
{
    [HarmonyPostfix]
    private static void Postfix(UiRecorderController __instance, TapeItem tape)
    {
        if (tape == null)
        {
            return;
        }

        try
        {
            RecorderPause.OnAudioStarted(__instance, tape);
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] pause start hook failed: {ex.GetType().Name}: {ex.Message}");
        }

        AudioSource source = null;
        try
        {
            source = __instance._recorderAudioSource;
        }
        catch
        {
            return;
        }

        if (source == null)
        {
            return;
        }

        if (tape.TapeId != null && tape.TapeId.StartsWith(SharedIds.TapePrefix, StringComparison.Ordinal))
        {
            RecorderPause.ApplyVolumeTo(source);
        }

        var clip = source.clip;
        TrackCache.Log?.LogInfo($"[Jukebox] PlayTape tapeId={tape.TapeId} clip={(clip != null ? clip.name : "<null>")}");


        if (clip != null || !JukeboxPlugin.PlayFallback.Value)
        {
            return;
        }

        if (tape.TapeId == null || !tape.TapeId.StartsWith(SharedIds.TapePrefix, StringComparison.Ordinal))
        {
            return;
        }

        // In a raid the game plays the tape through PlayTapeAudio, which already
        // owns an AudioSource. Starting our own copy on top of it played the
        // track twice.
        if (RaidAudioMark.PlayingNow(tape.TapeId))
        {
            Diag.Once(
                $"[Jukebox] fallback skipped for {tape.TapeId}: the game is already playing it");
            return;
        }

        if (TrackCache.TryGet(tape.TapeId, out var ourClip) && ourClip != null)
        {
            source.clip = ourClip;
            source.Play();
            TrackCache.Log?.LogInfo($"[Jukebox] fallback playback started for {tape.TapeId}");
        }
    }

}
