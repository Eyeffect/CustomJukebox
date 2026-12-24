using System;

using EFT;
using EFT.InventoryLogic;
using EFT.UI;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// The stash recorder panel starts a <see cref="StudyItemOperation"/> when a tape
/// is played. That operation is an async loop that pushes study progress every
/// frame for the whole tape duration. Two things go wrong with a tape the mod
/// supplies:
///
/// - a new tape is shown in the panel without the previous operation being
///   stopped, so every played tape leaves a loop running for its full length;
/// - when the inventory screen is closed, the panel's AudioSource is disabled
///   but the operation keeps calling SetStudyProgress. The vanilla handler then
///   calls AudioSource.Play() on that disabled source, and Unity logs
///   "Can not play a disabled audio source" with a full stack trace - hundreds
///   of times per second. That log flood stalls the game (and during a raid
///   load it can look like a freeze).
///
/// This guard ends the operation as soon as the panel can no longer play, and
/// skips the handler while the source is disabled.
/// </summary>
internal static class RecorderStudyGuard
{
    private const float InactiveLimitSeconds = 1.5f;

    private static RecorderPanel _panel;
    private static float _inactiveSince = -1f;
    private static float _nextTick;

    internal static void Remember(RecorderPanel panel)
    {
        if (panel != null)
        {
            _panel = panel;
        }
    }

    /// <summary>
    /// Called before the panel is re-shown. A running operation for a different
    /// tape belongs to a tape that is no longer in the panel, so it is ended.
    /// </summary>
    internal static void BeforeShow(RecorderPanel panel, TapeItem nextTape)
    {
        try
        {
            Remember(panel);
            _inactiveSince = -1f;

            var operation = panel != null ? panel._operation : null;
            if (operation == null || !IsModTape(operation) || operation.CurrentState == EStudyState.Stop)
            {
                return;
            }

            // Re-showing the same tape (for example after switching tabs) must
            // not cut the track that is currently playing.
            var playing = operation.Item?.TryCast<TapeItem>();
            if (playing != null && nextTape != null && playing.Id.ToString() == nextTape.Id.ToString())
            {
                return;
            }

            Stop(operation, "a different tape was shown");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] could not stop the previous recorder operation: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Called from the plugin update. Ends a mod tape's operation once its panel
    /// has been unable to play for a moment (screen closed, panel hidden).
    /// </summary>
    internal static void Tick()
    {
        var now = UnityEngine.Time.unscaledTime;
        if (now < _nextTick)
        {
            return;
        }

        _nextTick = now + 0.25f;

        try
        {
            var panel = _panel;
            if (panel == null)
            {
                _panel = null;
                _inactiveSince = -1f;
                return;
            }

            var operation = panel._operation;
            if (operation == null || !IsModTape(operation) || operation.CurrentState != EStudyState.Start)
            {
                _inactiveSince = -1f;
                return;
            }

            var source = panel._audioSource;
            if (source != null && source.isActiveAndEnabled)
            {
                _inactiveSince = -1f;
                return;
            }

            if (_inactiveSince < 0f)
            {
                _inactiveSince = now;
                return;
            }

            if (now - _inactiveSince < InactiveLimitSeconds)
            {
                return;
            }

            _inactiveSince = -1f;
            Stop(operation, "the recorder panel was closed while the tape was playing");
        }
        catch
        {
            // The guard must never break the recorder.
        }
    }

    /// <summary>
    /// Drops the panel from the raid that just ended. Its operation belongs to
    /// the scene that is going away, and the next panel is a new object.
    /// </summary>
    internal static void Forget()
    {
        _panel = null;
        _inactiveSince = -1f;
    }

    private static void Stop(StudyItemBaseOperation operation, string reason)
    {
        try
        {
            operation.Terminate();
            Diag.Once($"[SPTapes] ended the recorder study operation ({reason})");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] could not end the recorder study operation: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool IsModTape(StudyItemBaseOperation operation)
    {
        try
        {
            var tape = operation.Item?.TryCast<TapeItem>();
            return tape != null && ModTape.IsModName(tape.TapeId);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// The vanilla handler reacts to every study-progress tick by making sure the
/// panel audio is playing. With the panel closed that means Play() on a disabled
/// AudioSource, producing a warning (with stack trace) every frame. The call is
/// skipped in that state; <see cref="RecorderStudyGuard"/> ends the operation
/// instead, so nothing is lost.
/// </summary>
[HarmonyPatch(typeof(RecorderPanel), "StudyItemProgressChanged")]
internal static class StudyProgressGuardPatch
{
    [HarmonyPrefix]
    private static bool Prefix(RecorderPanel __instance, Item item, float progress, EStudyState state)
    {
        try
        {
            // Let the stop notification through so the panel state is cleaned.
            if (state == EStudyState.Stop || __instance == null)
            {
                return true;
            }

            var source = __instance._audioSource;
            if (source == null || source.isActiveAndEnabled)
            {
                return true;
            }

            RecorderStudyGuard.Remember(__instance);
        }
        catch
        {
            return true;
        }

        return false;
    }
}
