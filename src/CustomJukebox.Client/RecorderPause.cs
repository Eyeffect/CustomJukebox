using System;
using System.Collections.Generic;

using EFT;
using EFT.Communications;
using EFT.InputSystem;
using EFT.InventoryLogic;
using EFT.UI;

using HarmonyLib;

using UnityEngine;
using UnityEngine.UI;

namespace CustomJukebox.Client;

/// <summary>
/// Pause and resume for a mod tape that is playing on the recorder in a raid.
///
/// The game has no pause for the raid recorder: stopping is the only control the
/// context menu offers. This keeps the playback state the mod itself started
/// (the deck is left alone, so the held tape and the stamp do not move), pauses
/// the study operation, stops the audio and remembers where it was, and resumes
/// from that position. The right-click menu gets a Pause / Resume entry while
/// the recorder that is playing is the one being looked at.
/// </summary>
internal static class RecorderPause
{
    private sealed class PausedSource
    {
        internal AudioSource Source;
        internal IntPtr Pointer;
        internal bool Primary;
    }

    private static bool _active;
    private static bool _started;
    private static bool _paused;

    /// <summary>
    /// Set when the recorder key pauses a play that is still in its hands
    /// animation (armed, audio not started yet). The pause is applied the moment
    /// the audio starts, so a press during the animation is not lost.
    /// </summary>
    private static bool _pendingPause;

    private static string _recorderId;
    private static string _tapeId;
    private static UiRecorderController _ui;

    /// <summary>
    /// The inventory controller that owns the armed play. Every <c>Player</c> in
    /// a raid (bots included) has its own <c>PlayerRecorderController</c>; the
    /// controller a stop arrives on is compared against this one so a bot's
    /// stop (its death) is never mistaken for the local recorder stopping.
    /// </summary>
    private static InventoryController _owner;

    private static float _duration;
    private static float _elapsed;
    private static float _position;

    private static readonly List<PausedSource> PausedSources = new();

    private static NotificationTapeProgress _notification;
    private static TapeProgressNotificationView _view;
    private static float _savedTimer;
    private static bool _timerCaptured;
    private static bool _freezeErrorLogged;

    private static Il2CppSystem.Action _menuCallback;
    private static int _lastKeyFrame = -1;
    private static float _lastKeyTime = -100f;

    /// <summary>
    /// How long after a stop the player asked for the game may report the
    /// matching StopOperation. The game stops through a hands animation and an
    /// async continuation, so the stop arrives a moment after the request.
    /// </summary>
    private const float UserStopWindow = 20f;

    private static float _userStopUntil = -100f;

    /// <summary>
    /// Non-zero while the game's own StopOperation is running and the pause
    /// state was deliberately kept (an involuntary stop: death, teardown). Any
    /// stop signal the game sends from inside that call must not wipe it.
    /// </summary>
    private static int _involuntaryStopDepth;

    /// <summary>
    /// Last-resort audio source owned by the mod. Used when the game's recorder
    /// source is gone after an involuntary stop (for example the raid UI that
    /// owned it was torn down on death).
    /// </summary>
    private static AudioSource _fallback;

    /// <summary>Playback volume of a mod tape in percent: 25, 50, 75 or 100.</summary>
    internal static int VolumePercent = 100;

    internal static readonly int[] VolumeSteps = { 25, 50, 75, 100 };

    private static readonly List<Il2CppSystem.Action> VolumeCallbacks = new();

    private static GameObject _volumeRow;

    private static float VolumeFactor => Mathf.Clamp01(VolumePercent / 100f);

    internal static bool IsPaused => _paused;

    /// <summary>
    /// True while a mod tape is the one on the recorder, paused or not. It is
    /// set as soon as the game starts the play (the hands animation runs for
    /// several seconds before any audio starts), so the recorder key never falls
    /// through to the vanilla stop during that window. With nothing of ours on
    /// the recorder the game's own handling is left alone.
    /// </summary>
    internal static bool HasTape => _active;

    /// <summary>
    /// Handles the recorder key while a mod tape is on the recorder. Returns
    /// true when the command was consumed (toggled, or a repeat of a press that
    /// was already handled), false when the game should handle it. Shared by
    /// the input nodes the key can arrive at, so one press never toggles twice.
    /// </summary>
    internal static bool TryHandleKey(string node, ref InputNode.ETranslateResult result)
    {
        try
        {
            if (!HasTape)
            {
                KeyDiag.Note($"{node} saw key, nothing armed");
                return false;
            }

            var now = Time.unscaledTime;
            var frame = Time.frameCount;
            if (frame == _lastKeyFrame || now - _lastKeyTime < 0.05f)
            {
                result = InputNode.ETranslateResult.Block;
                KeyDiag.Note($"{node} repeat ignored");
                return true;
            }

            _lastKeyFrame = frame;
            _lastKeyTime = now;
            var wasPaused = _paused;
            var wasStarted = _started;
            Toggle();
            result = InputNode.ETranslateResult.Block;
            KeyDiag.Note($"{node} toggled -> {(_paused ? "paused" : "playing")}");
            Diag.Always(
                $"[SPTapes] recorder key: {(wasPaused ? "resumed" : "paused")} at {node} " +
                $"(started={wasStarted} pending={_pendingPause} nowPaused={_paused})");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] recorder key failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Arms the pause state for a mod tape the game has just been asked to play
    /// in a raid. Called from the inventory play entry point as soon as the play
    /// request is made, several seconds before the audio actually starts.
    /// </summary>
    internal static void Arm(TapeItem tape, RecorderItem recorder, InventoryController owner, string where)
    {
        try
        {
            if (tape == null || recorder == null || !ModTape.IsModTape(tape))
            {
                return;
            }

            var tapeId = tape.TapeId;
            var recorderId = recorder.Id.ToString();
            if (_active
                && string.Equals(tapeId, _tapeId, StringComparison.Ordinal)
                && string.Equals(recorderId, _recorderId, StringComparison.Ordinal)
                && !_started)
            {
                // The same play reported again while the hands animation is
                // still running: keep the armed state and any pending pause.
                if (owner != null)
                {
                    _owner = owner;
                }

                KeyDiag.Note($"same play already armed ({where}) pending={_pendingPause}");
                return;
            }

            // A different tape, or the same tape started over while it was
            // already playing/paused: begin from a clean state.
            Clear("new play");

            _active = true;
            _started = false;
            _paused = false;
            _pendingPause = false;
            _tapeId = tapeId;
            _recorderId = recorderId;
            _owner = owner;
            _ui = null;
            _duration = 0f;
            _elapsed = 0f;
            _position = 0f;
            _userStopUntil = -100f;
            PausedSources.Clear();

            if (TrackCache.TryGet(tapeId, out var clip) && clip != null)
            {
                _duration = clip.length;
            }

            KeyDiag.Note($"armed at {where} tape={CassetteBay.Short(tapeId)} recorder={CassetteBay.Short(recorderId)}");
            Diag.Always(
                $"[SPTapes] pause armed ({where}): tape={CassetteBay.Short(tapeId)} " +
                $"recorder={CassetteBay.Short(recorderId)} duration={_duration:F2}s");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] pause arm failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The inventory-level play entry point for a raid. A play (mod tape) arms
    /// the pause state; a stop (no tape) or a vanilla tape clears it.
    /// </summary>
    internal static void OnPlayTapeSignal(InventoryController owner, TapeItem tape, RecorderItem recorder)
    {
        try
        {
            if (tape == null)
            {
                Clear("PlayTape stop signal");
                return;
            }

            if (!ModTape.IsModTape(tape) || recorder == null)
            {
                Clear("another tape started (PlayTape)");
                return;
            }

            Arm(tape, recorder, owner, "PlayerOwnerInventoryController.PlayTape");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] pause play signal failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The inventory-level raid play. Called before the mod checks so a stop
    /// (no tape) and a vanilla tape also reset the pause state.
    /// </summary>
    internal static void OnPlayAudio(InventoryController owner, TapeItem tape, RecorderItem recorder)
    {
        try
        {
            if (tape == null)
            {
                Clear("playback stopped (no tape)");
                return;
            }

            if (!ModTape.IsModTape(tape) || recorder == null || owner == null || !RaidDeck.InRaid(owner))
            {
                Clear("another tape started");
                return;
            }

            Arm(tape, recorder, owner, "PlayTapeAudio");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] pause arm failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// True when this <c>PlayerRecorderController</c> belongs to the local
    /// player's inventory. Every player in the raid, bots included, has a
    /// recorder controller, and a bot's death stops its own controller; only the
    /// local one may drive the pause state.
    /// </summary>
    internal static bool IsLocalRecorder(PlayerRecorderController controller)
    {
        if (controller == null)
        {
            return false;
        }

        try
        {
            var bound = controller._controller;
            if (bound == null)
            {
                return _owner == null;
            }

            if (_owner != null)
            {
                return bound.Pointer == _owner.Pointer;
            }

            var context = ItemUiContext.Instance;
            var local = context != null ? context.RecorderController : null;
            if (local == null)
            {
                return true;
            }

            var localBound = local._controller;
            return localBound == null || localBound.Pointer == bound.Pointer;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The player asked the game to stop the recorder (right-click Stop, the
    /// vanilla stop key when nothing of ours is on the recorder, the panel's
    /// stop). The matching StopOperation arrives a moment later; the window
    /// marks it as a real stop rather than an involuntary one.
    /// </summary>
    internal static void NoteUserStop(string where)
    {
        try
        {
            if (!_active)
            {
                return;
            }

            _userStopUntil = Time.unscaledTime + UserStopWindow;
            KeyDiag.Note($"user stop requested: {where}");
            Diag.Always($"[SPTapes] stop requested by user: {where}");
        }
        catch
        {
            // Never break the game's stop path.
        }
    }

    /// <summary>
    /// Ends the pause state for a stop the player asked for and tells the deck
    /// to release the tape (return it to the inventory and clear the stamp).
    /// The right-click Stop path does not send the game's own stop signal
    /// (<c>PlayTape(null)</c>), so without this the recorder kept the stamp and
    /// the tape never came back.
    /// </summary>
    internal static void UserStop(string where)
    {
        var recorderId = _recorderId;
        NoteUserStop(where);
        Clear(where);
        if (!string.IsNullOrEmpty(recorderId))
        {
            RaidDeck.Stop(recorderId);
        }
    }

    /// <summary>
    /// PlayerRecorderController.StopOperation is about to run on the local
    /// player's recorder. A stop the player asked for, a natural end, or a play
    /// aborted before its audio started end the pause state. A stop nobody
    /// asked for (death, teardown) keeps it as a pause, so the next recorder key
    /// resumes instead of running the vanilla stop that would hand the tape
    /// back. Returns true when the involuntary-stop depth was raised and the
    /// postfix has to lower it again.
    /// </summary>
    internal static bool OnStopOperation(string where)
    {
        try
        {
            if (!_active)
            {
                return false;
            }

            var byUser = Time.unscaledTime <= _userStopUntil;
            KeyDiag.Note($"StopOperation ({where}) started={_started} paused={_paused} byUser={byUser}");

            if (byUser)
            {
                UserStop("user stop (StopOperation)");
                return false;
            }

            if (!_started)
            {
                var recorderId = _recorderId;
                Clear("play aborted before audio started");
                RaidDeck.Stop(recorderId);
                return false;
            }

            if (_paused)
            {
                _involuntaryStopDepth++;
                Diag.Always(
                    $"[SPTapes] stop operation while paused: pause kept at {_position:F2}s " +
                    "so the next recorder key resumes");
                return true;
            }

            if (IsAtNaturalEnd())
            {
                Clear("tape reached its end");
                return false;
            }

            _involuntaryStopDepth++;
            BeginExternalPause(where);
            return true;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] stop operation handling failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static void EndStopOperation()
    {
        if (_involuntaryStopDepth > 0)
        {
            _involuntaryStopDepth--;
        }
    }

    /// <summary>
    /// UiRecorderController.StopTape stops the game's own recorder audio. While
    /// paused (or inside an involuntary stop) the pause state is kept: the audio
    /// is already silent and the tape is still with the recorder. Otherwise it
    /// is the game's stop taking effect, so the state ends.
    /// </summary>
    internal static void OnStopTape()
    {
        try
        {
            if (!_active)
            {
                return;
            }

            if (_involuntaryStopDepth > 0)
            {
                Diag.Once("[SPTapes] StopTape during an involuntary stop: pause state kept");
                return;
            }

            if (_paused)
            {
                Diag.Once("[SPTapes] StopTape while paused: pause state kept");
                return;
            }

            KeyDiag.Note("UiRecorderController.StopTape");
            UserStop("UiRecorderController.StopTape");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] StopTape handling failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The game stopped the recorder without being asked (death, teardown).
    /// Keep the state as a pause at the current position so the next recorder
    /// key resumes the tape instead of falling through to the vanilla stop.
    /// </summary>
    private static void BeginExternalPause(string where)
    {
        var ui = _ui;
        var primary = (AudioSource)null;
        try
        {
            primary = ui != null ? ui._recorderAudioSource : null;
        }
        catch
        {
            primary = null;
        }

        var pos = CurrentPosition(primary);
        _position = pos;
        _elapsed = pos;
        _paused = true;
        _pendingPause = false;

        StopSources(primary);

        var view = FindView(_view);
        if (view != null)
        {
            _view = view;
            _savedTimer = view._timer;
            _timerCaptured = true;
            _freezeErrorLogged = false;
            FreezeView(view);
            RetitleKey(view, true);
        }

        var recent = KeyDiag.Recent(6);
        Diag.Always(
            $"[SPTapes] involuntary stop ({where}) turned into a pause at {pos:F2}s " +
            $"(tape={CassetteBay.Short(_tapeId)} recorder={CassetteBay.Short(_recorderId)} " +
            $"sources={PausedSources.Count})" +
            (recent.Length > 0 ? $" recent=[{recent}]" : string.Empty));
    }

    private static float CurrentPosition(AudioSource primary)
    {
        var pos = _elapsed;
        if (primary != null)
        {
            try
            {
                if (primary.isPlaying && primary.clip != null && primary.clip.length > 0f
                    && primary.time > 0f && primary.time < primary.clip.length)
                {
                    pos = primary.time;
                }
            }
            catch
            {
                // Keep the mod's own clock.
            }
        }

        if (_duration > 0f)
        {
            return Mathf.Clamp(pos, 0f, _duration);
        }

        return Mathf.Max(0f, pos);
    }

    private static bool IsAtNaturalEnd()
    {
        if (_duration > 0f && _elapsed >= _duration - 1f)
        {
            return true;
        }

        try
        {
            var primary = _ui != null ? _ui._recorderAudioSource : null;
            if (primary != null && primary.clip != null && primary.clip.length > 0f)
            {
                var length = primary.clip.length;
                if (primary.time >= length - 0.75f)
                {
                    return true;
                }
            }
        }
        catch
        {
            // No readable source; fall back to the mod's own clock above.
        }

        return false;
    }

    /// <summary>
    /// UiRecorderController.PlayTape has just run for the raid tape: this is the
    /// audio source and the moment the elapsed timer starts. If the recorder key
    /// paused the play while its hands animation was still running, the pause is
    /// applied here, at position zero.
    /// </summary>
    internal static void OnAudioStarted(UiRecorderController ui, TapeItem tape)
    {
        try
        {
            if (!_active || tape == null || string.IsNullOrEmpty(tape.TapeId))
            {
                return;
            }

            if (!string.Equals(tape.TapeId, _tapeId, StringComparison.Ordinal))
            {
                return;
            }

            var wasStarted = _started;
            _ui = ui;
            _started = true;
            _elapsed = 0f;
            _position = 0f;

            if (wasStarted)
            {
                // The game started the same tape over while the mod still had it
                // as playing or paused: the new playback starts from zero.
                _paused = false;
                _pendingPause = false;
                PausedSources.Clear();
                RetitleKey(_view, false);
                Diag.Always(
                    $"[SPTapes] raid playback restarted by the game: tape={CassetteBay.Short(_tapeId)} " +
                    "clock reset to zero");
            }

            if (TrackCache.TryGet(_tapeId, out var clip) && clip != null)
            {
                _duration = clip.length;
            }

            var source = (AudioSource)null;
            try
            {
                source = ui != null ? ui._recorderAudioSource : null;
            }
            catch
            {
                source = null;
            }

            ApplyVolumeTo(source);

            Diag.Always(
                $"[SPTapes] raid playback started: tape={CassetteBay.Short(_tapeId)} " +
                $"recorder={CassetteBay.Short(_recorderId)} source={(source != null)} " +
                $"pendingPause={_pendingPause}");

            if (_pendingPause)
            {
                _pendingPause = false;
                _paused = false;
                Pause();
                KeyDiag.Note("pending pause applied at audio start");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] pause start hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void OnNotificationView(TapeProgressNotificationView view, NotificationTapeProgress notification)
    {
        try
        {
            if (!_active || view == null)
            {
                return;
            }

            _view = view;
            _notification = notification ?? view._source;
            _savedTimer = view._timer;
            _timerCaptured = true;

            RetitleKey(view, _paused);
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] notification view hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static bool ShouldSuppressStop(NotificationTapeProgress notification)
    {
        try
        {
            if (!_active || !_paused || notification == null)
            {
                return false;
            }

            if (_notification != null && _notification.Pointer == notification.Pointer)
            {
                return true;
            }

            var ui = _ui;
            if (ui != null && ui._activePlaybackNotification != null
                && ui._activePlaybackNotification.Pointer == notification.Pointer)
            {
                return true;
            }
        }
        catch
        {
            // Never break the game's notification path.
        }

        return false;
    }

    internal static bool CanToggle(RecorderItem recorder)
    {
        try
        {
            return _active && recorder != null && !string.IsNullOrEmpty(_recorderId)
                && string.Equals(recorder.Id.ToString(), _recorderId, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    internal static void Toggle()
    {
        if (_paused)
        {
            Resume();
        }
        else
        {
            Pause();
        }
    }

    private static void ToggleFromMenu(string recorderId)
    {
        try
        {
            if (!_active)
            {
                Diag.Once("[SPTapes] recorder menu: pause clicked with nothing playing");
                return;
            }

            if (!string.Equals(recorderId, _recorderId, StringComparison.Ordinal))
            {
                Diag.Once("[SPTapes] recorder menu: pause clicked for another recorder");
                return;
            }

            Toggle();
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] recorder menu action failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void AddMenuInteraction(EFT.InventoryLogic.ItemContext itemContext, ContextInteractions<EItemInfoButton> interactions)
    {
        try
        {
            if (itemContext == null || interactions == null)
            {
                return;
            }

            var item = itemContext.Item;
            if (item == null)
            {
                return;
            }

            var recorder = item.TryCast<RecorderItem>();
            if (recorder == null || !CanToggle(recorder))
            {
                return;
            }

            var paused = _paused;
            var id = paused ? "CustomJukebox.Resume" : "CustomJukebox.Pause";
            var caption = paused ? "Resume" : "Pause";
            var recorderId = _recorderId;

            System.Action managed = () => ToggleFromMenu(recorderId);
            Il2CppSystem.Action native = managed;
            _menuCallback = native;

            var icon = paused ? RecorderMenuIcon.Resume() : RecorderMenuIcon.Pause();

            interactions.AddDynamicInteraction(id, caption, native, icon, null, null);
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] recorder menu hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Pause()
    {
        if (!_active || _paused)
        {
            return;
        }

        if (!_started)
        {
            // The game is still running the hands animation before the audio
            // starts. Remember the pause; OnAudioStarted applies it at once.
            _paused = true;
            _pendingPause = true;
            KeyDiag.Note("pause pending (audio not started yet)");
            Diag.Always(
                $"[SPTapes] paused before audio started: tape={CassetteBay.Short(_tapeId)} " +
                $"recorder={CassetteBay.Short(_recorderId)} (applied when the audio starts)");
            return;
        }

        var ui = _ui;
        try
        {
            _paused = true;
            _pendingPause = false;

            var controller = LocalRecorder();
            var operation = controller != null ? controller._activeOperation : null;
            var primary = ui != null ? ui._recorderAudioSource : null;
            var pos = CurrentPosition(primary);
            _position = pos;

            if (operation != null)
            {
                try
                {
                    operation.Pause();
                }
                catch (Exception ex)
                {
                    Diag.Warn($"[SPTapes] pause operation failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            StopSources(primary);

            var view = FindView(_view);
            if (view != null)
            {
                _view = view;
                _savedTimer = view._timer;
                _timerCaptured = true;
                _freezeErrorLogged = false;
                FreezeView(view);
                RetitleKey(view, true);
            }

            Diag.Always(
                $"[SPTapes] paused: tape={CassetteBay.Short(_tapeId)} recorder={CassetteBay.Short(_recorderId)} " +
                $"pos={_position:F2}s sources={PausedSources.Count} view={(view != null)}");
        }
        catch (Exception ex)
        {
            _paused = false;
            Diag.Warn($"[SPTapes] pause failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static PlayerRecorderController LocalRecorder()
    {
        try
        {
            var context = ItemUiContext.Instance;
            return context != null ? context.RecorderController : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPlaying(AudioSource source)
    {
        try
        {
            return source.isPlaying;
        }
        catch
        {
            return false;
        }
    }

    private static void StopSources(AudioSource primary)
    {
        PausedSources.Clear();

        TrackCache.TryGet(_tapeId, out var ourClip);

        var primaryPointer = IntPtr.Zero;
        if (primary != null)
        {
            try
            {
                primaryPointer = primary.Pointer;
            }
            catch
            {
                primary = null;
            }
        }

        var seen = new HashSet<IntPtr>();
        var all = Resources.FindObjectsOfTypeAll<AudioSource>();
        for (var i = 0; i < all.Length; i++)
        {
            var source = all[i];
            if (source == null)
            {
                continue;
            }

            IntPtr pointer;
            try
            {
                pointer = source.Pointer;
            }
            catch
            {
                continue;
            }

            if (pointer == IntPtr.Zero || !seen.Add(pointer))
            {
                continue;
            }

            var isPrimary = pointer == primaryPointer;
            var hasOurClip = false;
            if (ourClip != null)
            {
                try
                {
                    hasOurClip = source.clip != null && source.clip.Pointer == ourClip.Pointer;
                }
                catch
                {
                    hasOurClip = false;
                }
            }

            if (!isPrimary && !hasOurClip)
            {
                continue;
            }

            // Only a source that is actually playing is a live copy of the tape.
            // A stopped source that still has the clip assigned (for example the
            // game's recorder source after a fallback resume) must not be
            // restarted on the next resume as well, or the tape plays twice.
            if (!IsPlaying(source))
            {
                continue;
            }

            StopOne(source, pointer, isPrimary, hasOurClip);
        }

        // Nothing was playing (for example a pause right as the audio starts,
        // before the source is live): keep the recorder source as the anchor so
        // the resume has somewhere to start.
        if (PausedSources.Count == 0 && primary != null)
        {
            StopOne(primary, primaryPointer, true, false);
        }
    }

    private static void StopOne(AudioSource source, IntPtr pointer, bool primary, bool hasOurClip)
    {
        try
        {
            var time = 0f;
            try
            {
                time = source.time;
            }
            catch
            {
                // Log what is available even if the property fails.
            }

            PausedSources.Add(new PausedSource { Source = source, Pointer = pointer, Primary = primary });
            source.Stop();

            Diag.Always(
                $"[SPTapes] pause source: '{SafeName(source)}' primary={primary} ourClip={hasOurClip} time={time:F2}s");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] pause source stop failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Resume()
    {
        if (!_active || !_paused)
        {
            return;
        }

        try
        {
            if (!_started)
            {
                // Paused during the hands animation and the key was pressed
                // again before the audio started: cancel the pending pause and
                // let the play run when its audio starts.
                _paused = false;
                _pendingPause = false;
                KeyDiag.Note("pending pause cancelled");
                Diag.Always($"[SPTapes] resumed before audio started: pending pause cancelled " +
                    $"(tape={CassetteBay.Short(_tapeId)} recorder={CassetteBay.Short(_recorderId)})");
                return;
            }

            TrackCache.TryGet(_tapeId, out var clip);
            if (clip == null)
            {
                TrackCache.RequestDecode(_tapeId, true);
                TrackCache.TryGet(_tapeId, out clip);
            }

            if (clip == null)
            {
                Diag.Warn(
                    $"[SPTapes] resume: no clip for {CassetteBay.Short(_tapeId)}, staying paused");
                return;
            }

            _paused = false;
            _pendingPause = false;

            var controller = LocalRecorder();
            var operation = controller != null ? controller._activeOperation : null;
            if (operation != null)
            {
                try
                {
                    operation.Resume();
                }
                catch (Exception ex)
                {
                    Diag.Warn($"[SPTapes] resume operation failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            var pos = Mathf.Max(0f, _position);
            if (clip.length > 0f && pos > clip.length - 0.1f)
            {
                pos = Mathf.Max(0f, clip.length - 0.1f);
            }

            var restarted = 0;
            var usedFallback = false;
            for (var i = 0; i < PausedSources.Count; i++)
            {
                var entry = PausedSources[i];
                var source = entry.Source;
                if (source == null)
                {
                    continue;
                }

                try
                {
                    if (source.Pointer != entry.Pointer)
                    {
                        continue;
                    }

                    source.Stop();
                    source.clip = clip;
                    source.time = pos;
                    ApplyVolumeTo(source);
                    source.Play();
                    restarted++;

                    Diag.Always(
                        $"[SPTapes] resume source: '{SafeName(source)}' primary={entry.Primary} pos={pos:F2}s");
                }
                catch (Exception ex)
                {
                    Diag.Once($"[SPTapes] resume source failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            if (restarted == 0)
            {
                var primary = (AudioSource)null;
                try
                {
                    primary = _ui != null ? _ui._recorderAudioSource : null;
                }
                catch
                {
                    primary = null;
                }

                if (primary != null)
                {
                    try
                    {
                        primary.Stop();
                        primary.clip = clip;
                        primary.time = pos;
                        ApplyVolumeTo(primary);
                        primary.Play();
                        restarted++;
                        Diag.Always($"[SPTapes] resume source: fallback to recorder source pos={pos:F2}s");
                    }
                    catch (Exception ex)
                    {
                        Diag.Warn($"[SPTapes] resume fallback failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            if (restarted == 0)
            {
                var fallback = EnsureFallback();
                if (fallback != null)
                {
                    try
                    {
                        fallback.Stop();
                        fallback.clip = clip;
                        fallback.time = pos;
                        ApplyVolumeTo(fallback);
                        fallback.Play();
                        restarted++;
                        usedFallback = true;
                        Diag.Always($"[SPTapes] resume source: mod fallback source pos={pos:F2}s");
                    }
                    catch (Exception ex)
                    {
                        Diag.Warn($"[SPTapes] resume fallback source failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            if (restarted > 0 && !usedFallback)
            {
                StopFallback();
            }

            PausedSources.Clear();
            _elapsed = pos;
            _position = pos;

            var view = _view;
            RetitleKey(view, false);
            KeyDiag.Note($"resumed pos={pos:F2} restarted={restarted} fallback={usedFallback}");
            Diag.Always(
                $"[SPTapes] resumed: tape={CassetteBay.Short(_tapeId)} recorder={CassetteBay.Short(_recorderId)} " +
                $"pos={pos:F2}s restarted={restarted} fallback={usedFallback}");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] resume failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static AudioSource EnsureFallback()
    {
        try
        {
            if (_fallback != null)
            {
                var existing = _fallback.gameObject;
                if (existing != null)
                {
                    return _fallback;
                }
            }
        }
        catch
        {
            _fallback = null;
        }

        try
        {
            var host = new GameObject("CustomJukeboxPauseSource");
            UnityEngine.Object.DontDestroyOnLoad(host);
            _fallback = host.AddComponent<AudioSource>();
            _fallback.playOnAwake = false;
            _fallback.loop = false;
            _fallback.spatialBlend = 0f;
            _fallback.volume = VolumeFactor;
            Diag.Once("[SPTapes] pause fallback audio source created");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] pause fallback source failed: {ex.GetType().Name}: {ex.Message}");
            _fallback = null;
        }

        return _fallback;
    }

    /// <summary>
    /// Sets the recorder volume from the menu row. The value is stored in the
    /// config and applied to the source that is playing the current mod tape.
    /// </summary>
    internal static void ChangeVolume(int percent)
    {
        try
        {
            VolumePercent = Mathf.Clamp(percent, 0, 100);

            try
            {
                var entry = JukeboxPlugin.VolumePercent;
                if (entry != null)
                {
                    entry.Value = VolumePercent;
                }
            }
            catch
            {
                // The buttons still work when the config entry is missing.
            }

            ApplyVolume();
            Diag.Always($"[SPTapes] recorder volume set to {VolumePercent}%");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] recorder volume change failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void ApplyVolumeTo(AudioSource source)
    {
        if (source == null)
        {
            return;
        }

        try
        {
            source.volume = VolumeFactor;
        }
        catch
        {
            // A released source needs no volume.
        }
    }

    private static void ApplyVolume()
    {
        var primary = (AudioSource)null;
        try
        {
            primary = _ui != null ? _ui._recorderAudioSource : null;
        }
        catch
        {
            primary = null;
        }

        ApplyVolumeTo(primary);
        ApplyVolumeTo(_fallback);

        for (var i = 0; i < PausedSources.Count; i++)
        {
            ApplyVolumeTo(PausedSources[i].Source);
        }

        try
        {
            TrackCache.TryGet(_tapeId, out var clip);
            if (clip == null)
            {
                return;
            }

            var all = Resources.FindObjectsOfTypeAll<AudioSource>();
            for (var i = 0; i < all.Length; i++)
            {
                var source = all[i];
                if (source == null)
                {
                    continue;
                }

                try
                {
                    var playing = source.clip;
                    if (playing != null && playing.Pointer == clip.Pointer)
                    {
                        ApplyVolumeTo(source);
                    }
                }
                catch
                {
                    // Skip a source that cannot be read.
                }
            }
        }
        catch
        {
            // The recorder source above still gets the new volume.
        }
    }

    /// <summary>Drops the volume row and its callbacks before the next menu build.</summary>
    internal static void DropVolumeRow()
    {
        var row = _volumeRow;
        _volumeRow = null;
        VolumeCallbacks.Clear();

        if (row == null)
        {
            return;
        }

        try
        {
            row.transform.SetParent(null, false);
            UnityEngine.Object.Destroy(row);
        }
        catch
        {
            // Already gone with the menu.
        }
    }

    internal static void SetVolumeRow(GameObject row)
    {
        _volumeRow = row;
    }

    /// <summary>Keeps one native callback alive for each volume button.</summary>
    internal static Il2CppSystem.Action VolumeCallback(int step)
    {
        System.Action managed = () => ChangeVolume(step);
        Il2CppSystem.Action native = managed;
        VolumeCallbacks.Add(native);
        return native;
    }

    private static void StopFallback()
    {
        try
        {
            if (_fallback != null)
            {
                _fallback.Stop();
                _fallback.clip = null;
            }
        }
        catch
        {
            _fallback = null;
        }
    }

    private static TapeProgressNotificationView FindView(TapeProgressNotificationView current)
    {
        if (current != null)
        {
            return current;
        }

        try
        {
            var notification = _notification;
            if (notification == null && _ui != null)
            {
                notification = _ui._activePlaybackNotification;
            }

            var views = Resources.FindObjectsOfTypeAll<TapeProgressNotificationView>();
            for (var i = 0; i < views.Length; i++)
            {
                var candidate = views[i];
                if (candidate == null)
                {
                    continue;
                }

                if (notification != null && candidate._source != null
                    && candidate._source.Pointer == notification.Pointer)
                {
                    _notification = notification;
                    return candidate;
                }
            }

            if (notification != null && views.Length > 0)
            {
                for (var i = 0; i < views.Length; i++)
                {
                    var candidate = views[i];
                    if (candidate != null && candidate._timerCoroutine != null && candidate._totalTime > 0f)
                    {
                        return candidate;
                    }
                }
            }
        }
        catch
        {
            // A missing view only means the label cannot be frozen.
        }

        return current;
    }

    private static void FreezeView(TapeProgressNotificationView view)
    {
        try
        {
            if (view == null || !_timerCaptured)
            {
                return;
            }

            view._timer = _savedTimer;
            var label = view._timerLabel;
            if (label != null)
            {
                label.text = view.GetTimeString(_savedTimer);
            }

            RetitleKey(view, true);
        }
        catch (Exception ex)
        {
            if (!_freezeErrorLogged)
            {
                _freezeErrorLogged = true;
                Diag.Once($"[SPTapes] freeze notification timer failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// The tape notification prints the recorder key as a stop hint ("Stop: (M)").
    /// The key now pauses while a mod tape plays, so the word in front of the
    /// binding is swapped; the binding itself is left as the game formatted it.
    /// </summary>
    private static void RetitleKey(TapeProgressNotificationView view, bool paused)
    {
        try
        {
            var label = view != null ? view._keyLabel : null;
            if (label == null)
            {
                return;
            }

            var text = label.text;
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            int colon = text.IndexOf(':');
            var binding = colon >= 0 ? text.Substring(colon) : " (M)";
            var wanted = (paused ? "Resume" : "Pause") + binding;
            if (!string.Equals(text, wanted, StringComparison.Ordinal))
            {
                label.text = wanted;
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] key hint retitle failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void Tick()
    {
        try
        {
            if (!_active)
            {
                return;
            }

            if (_started && !_paused)
            {
                _elapsed += Time.unscaledDeltaTime;
                if (_duration > 0f && _elapsed > _duration)
                {
                    _elapsed = _duration;
                }
            }

            if (_paused && _view != null)
            {
                if (!_timerCaptured)
                {
                    _savedTimer = _view._timer;
                    _timerCaptured = true;
                }

                FreezeView(_view);
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] pause tick failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string SafeName(AudioSource source)
    {
        try
        {
            return source != null && source.name != null ? source.name : "<null>";
        }
        catch
        {
            return "<released>";
        }
    }

    internal static void Clear(string reason)
    {
        var wasActive = _active;
        var tape = _tapeId;
        var recorder = _recorderId;

        _active = false;
        _started = false;
        _paused = false;
        _pendingPause = false;
        _recorderId = null;
        _tapeId = null;
        _owner = null;
        _ui = null;
        _duration = 0f;
        _elapsed = 0f;
        _position = 0f;
        _userStopUntil = -100f;
        _involuntaryStopDepth = 0;
        _notification = null;
        _view = null;
        _savedTimer = 0f;
        _timerCaptured = false;
        _freezeErrorLogged = false;
        PausedSources.Clear();
        StopFallback();

        if (wasActive)
        {
            Diag.Always(
                $"[SPTapes] pause state cleared: {reason} " +
                $"(tape={CassetteBay.Short(tape)} recorder={CassetteBay.Short(recorder)})");
        }
    }
}

[HarmonyPatch(typeof(ItemUiContext), nameof(ItemUiContext.GetItemContextInteractions))]
internal static class RecorderContextMenuPatch
{
    [HarmonyPostfix]
    private static void Postfix(EFT.InventoryLogic.ItemContext itemContext, ContextInteractions<EItemInfoButton> __result)
    {
        RecorderPause.AddMenuInteraction(itemContext, __result);
    }
}

[HarmonyPatch(typeof(TapeProgressNotificationView), nameof(TapeProgressNotificationView.Init))]
internal static class TapeProgressViewHook
{
    [HarmonyPostfix]
    private static void Postfix(TapeProgressNotificationView __instance, NotificationTapeProgress notification)
    {
        RecorderPause.OnNotificationView(__instance, notification);
    }
}

[HarmonyPatch(typeof(NotificationTapeProgress), nameof(NotificationTapeProgress.RiseStopEvent))]
internal static class TapeProgressStopEventHook
{
    [HarmonyPrefix]
    private static bool Prefix(NotificationTapeProgress __instance)
    {
        return !RecorderPause.ShouldSuppressStop(__instance);
    }
}

[HarmonyPatch(typeof(ItemUiContext), nameof(ItemUiContext.StopRecorder))]
internal static class RecorderPauseStopRecorderHook
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        RecorderPause.UserStop("ItemUiContext.StopRecorder");
    }
}

/// <summary>
/// The player asked for a stop: right-click Stop on the recorder, the vanilla
/// stop key (when nothing of ours is on the recorder), or the panel's stop.
/// The matching PlayerRecorderController.StopOperation follows a moment later
/// and is then treated as a real stop instead of an involuntary one.
/// </summary>
[HarmonyPatch(typeof(EFT.Player.PlayerOwnerInventoryController), "StopRecorderOperation")]
internal static class RecorderPauseUserStopHook
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        RecorderPause.NoteUserStop("PlayerOwnerInventoryController.StopRecorderOperation");
    }
}

/// <summary>
/// The recorder key (M by default). While a mod tape is the one playing it
/// pauses and resumes instead of stopping: the command is consumed, so the
/// game's stop path never runs. With nothing of ours playing the vanilla
/// handling is left untouched.
///
/// In a raid the key reaches the UI context (which owns the recorder play and
/// stop handlers) rather than the hands' `RecorderInputTranslator`; both nodes
/// are hooked, and the shared handler debounces so one press toggles once.
/// </summary>
[HarmonyPatch(typeof(ItemUiContext), nameof(ItemUiContext.TranslateCommand))]
internal static class RecorderPauseKeyHook
{
    [HarmonyPrefix]
    private static bool Prefix(ECommand command, ref InputNode.ETranslateResult __result)
    {
        if (command != ECommand.Recorder)
        {
            return true;
        }

        return !RecorderPause.TryHandleKey("ItemUiContext", ref __result);
    }
}

[HarmonyPatch(typeof(RecorderInputTranslator), nameof(RecorderInputTranslator.TranslateCommand))]
internal static class RecorderPauseKeyTranslatorHook
{
    [HarmonyPrefix]
    private static bool Prefix(ECommand command, ref InputNode.ETranslateResult __result)
    {
        if (command != ECommand.Recorder)
        {
            return true;
        }

        return !RecorderPause.TryHandleKey("RecorderInputTranslator", ref __result);
    }
}

/// <summary>
/// The player-owner tree's recorder key handler. In a raid the key can fall
/// through the UI tree to this node, whose vanilla handling is the stop/play
/// path (PlayerOwnerInventoryController.PlayTape). While a mod tape is on the
/// recorder the key is consumed here too, so that stop path never runs.
/// </summary>
[HarmonyPatch(typeof(PlayerInputTranslator), nameof(PlayerInputTranslator.TranslateCommand))]
internal static class RecorderPausePlayerKeyHook
{
    [HarmonyPrefix]
    private static bool Prefix(ECommand command, ref InputNode.ETranslateResult __result)
    {
        if (command != ECommand.Recorder)
        {
            return true;
        }

        return !RecorderPause.TryHandleKey("PlayerInputTranslator", ref __result);
    }
}

/// <summary>
/// The two menu glyphs. The game's context menu button shows its icon through a
/// plain Image, so the sprites are drawn once into small textures: two bars for
/// pause, a triangle for resume. They are white and the button tint does the
/// colouring, the same way the vanilla glyphs behave.
/// </summary>
internal static class RecorderMenuIcon
{
    private const int Size = 64;

    private static Sprite _pause;
    private static Sprite _resume;
    private static Texture2D _pauseTexture;
    private static Texture2D _resumeTexture;

    internal static Sprite Pause()
    {
        if (_pause == null)
        {
            _pauseTexture = Draw(true);
            _pause = ToSprite(_pauseTexture, "jbx_pause");
        }

        return _pause;
    }

    internal static Sprite Resume()
    {
        if (_resume == null)
        {
            _resumeTexture = Draw(false);
            _resume = ToSprite(_resumeTexture, "jbx_resume");
        }

        return _resume;
    }

    private static Sprite ToSprite(Texture2D texture, string name)
    {
        var sprite = Sprite.Create(texture, new Rect(0f, 0f, Size, Size), new Vector2(0.5f, 0.5f), 100f);
        sprite.name = name;
        return sprite;
    }

    private static Texture2D Draw(bool pause)
    {
        var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
        texture.filterMode = FilterMode.Bilinear;
        texture.wrapMode = TextureWrapMode.Clamp;

        var clear = new Color(1f, 1f, 1f, 0f);
        var solid = new Color(1f, 1f, 1f, 1f);

        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                texture.SetPixel(x, y, clear);
            }
        }

        if (pause)
        {
            Fill(texture, 18, 12, 12, 40, solid);
            Fill(texture, 34, 12, 12, 40, solid);
        }
        else
        {
            for (int y = 12; y < 52; y++)
            {
                int dy = Math.Abs(y - 31);
                int width = (int)((20 - dy) * 1.7f);
                if (width > 0)
                {
                    Fill(texture, 20, y, width, 1, solid);
                }
            }
        }

        texture.Apply();
        return texture;
    }

    private static void Fill(Texture2D texture, int x0, int y0, int width, int height, Color color)
    {
        for (int y = y0; y < y0 + height; y++)
        {
            for (int x = x0; x < x0 + width; x++)
            {
                if (x >= 0 && x < Size && y >= 0 && y < Size)
                {
                    texture.SetPixel(x, y, color);
                }
            }
        }
    }
}

/// <summary>
/// The menu adds dynamic entries after the fixed buttons, so the Pause / Resume
/// entry lands under Discard. This patch gives the entry the icon the vanilla
/// buttons get from their own template and moves it above the Stop button.
///
/// The Stop button is found by identity, not by caption: the fixed buttons are
/// pooled per template, and the template for EItemInfoButton.StopTape is in the
/// container's specified buttons, so its live instance is the one in the pool's
/// in-use set.
/// </summary>
[HarmonyPatch(typeof(InteractionButtonsContainer), "CreateDynamicContextButton")]
internal static class RecorderContextButtonPatch
{
    private const string PauseId = "CustomJukebox.Pause";
    private const string ResumeId = "CustomJukebox.Resume";

    private static int _childrenBefore;

    [HarmonyPrefix]
    private static void Prefix(InteractionButtonsContainer __instance)
    {
        try
        {
            var container = __instance != null ? __instance._buttonsContainer : null;
            _childrenBefore = container != null ? container.childCount : -1;
        }
        catch
        {
            _childrenBefore = -1;
        }
    }

    [HarmonyPostfix]
    private static void Postfix(InteractionButtonsContainer __instance, DynamicContextInteraction interaction)
    {
        try
        {
            if (__instance == null || interaction == null || !IsOurs(interaction))
            {
                return;
            }

            var container = __instance._buttonsContainer;
            if (container == null || container.childCount == 0)
            {
                return;
            }

            int index = _childrenBefore >= 0 && _childrenBefore < container.childCount
                ? _childrenBefore
                : container.childCount - 1;

            var ours = container.GetChild(index);
            if (ours == null)
            {
                return;
            }

            var stop = FindStop(container, ours);
            ApplyIcon(ours, IsResume(interaction), stop);

            if (stop == null)
            {
                Diag.Once("[SPTapes] recorder menu: stop button not found, entry left at the end");
            }
            else if (!SameParent(ours, stop))
            {
                Diag.Once("[SPTapes] recorder menu: stop button is in another container, entry left at the end");
            }
            else
            {
                int stopIndex = stop.GetSiblingIndex();
                ours.SetSiblingIndex(stopIndex);
                LayoutRebuilder.ForceRebuildLayoutImmediate(container);
                Diag.Once($"[SPTapes] recorder menu: '{interaction.Key}' placed above Stop");
            }

            EnsureVolumeRow(__instance, container, stop);
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] recorder menu layout failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool IsOurs(DynamicContextInteraction interaction)
    {
        string id = interaction.Id;
        if (id != null && (string.Equals(id, PauseId, StringComparison.Ordinal) ||
                           string.Equals(id, ResumeId, StringComparison.Ordinal)))
        {
            return true;
        }

        string key = interaction.Key;
        return key != null && (string.Equals(key, "Pause", StringComparison.Ordinal) ||
                               string.Equals(key, "Resume", StringComparison.Ordinal));
    }

    private static bool IsResume(DynamicContextInteraction interaction)
    {
        string id = interaction.Id;
        if (id != null)
        {
            return string.Equals(id, ResumeId, StringComparison.Ordinal);
        }

        return string.Equals(interaction.Key, "Resume", StringComparison.Ordinal);
    }

    private static void ApplyIcon(Transform button, bool resume, Transform stop)
    {
        var simple = button.GetComponent<SimpleContextMenuButton>();
        var menuButton = simple != null ? simple.TryCast<ContextMenuButton>() : null;
        if (menuButton == null)
        {
            Diag.Once("[SPTapes] recorder menu: entry is not a ContextMenuButton, icon skipped");
            return;
        }

        var sprite = resume ? RecorderMenuIcon.Resume() : RecorderMenuIcon.Pause();

        if (menuButton._icon != null)
        {
            menuButton._icon.sprite = sprite;
            menuButton._icon.color = Tint(stop);
            menuButton._icon.enabled = true;
        }

        if (menuButton._iconContainer != null)
        {
            menuButton._iconContainer.SetActive(true);
        }

        if (menuButton._iconLabel != null && menuButton._iconLabel.gameObject != null)
        {
            menuButton._iconLabel.gameObject.SetActive(false);
        }
    }

    private static Color Tint(Transform stop)
    {
        try
        {
            var simple = stop != null ? stop.GetComponent<SimpleContextMenuButton>() : null;
            var menuButton = simple != null ? simple.TryCast<ContextMenuButton>() : null;
            if (menuButton != null && menuButton._icon != null)
            {
                return menuButton._icon.color;
            }
        }
        catch
        {
            // The tint is a nicety; white is the default look.
        }

        return Color.white;
    }

    /// <summary>
    /// The Stop button of the menu that was just built. Its icon sprite is named
    /// after the interaction (`StopTape`), which does not depend on the game's
    /// language the way the caption does. The children are searched from the end
    /// because earlier builds of the same menu leave their buttons behind.
    /// </summary>
    private static Transform FindStop(RectTransform container, Transform ours)
    {
        return Scan(container, ours, true) ?? Scan(container, ours, false);
    }

    private static Transform Scan(RectTransform container, Transform ours, bool byIcon)
    {
        int oursId = ours != null ? ours.GetInstanceID() : 0;

        for (int i = container.childCount - 1; i >= 0; i--)
        {
            var child = container.GetChild(i);
            if (child == null || child.GetInstanceID() == oursId)
            {
                continue;
            }

            var simple = child.GetComponent<SimpleContextMenuButton>();
            var menuButton = simple != null ? simple.TryCast<ContextMenuButton>() : null;
            if (menuButton == null)
            {
                continue;
            }

            if (byIcon)
            {
                var sprite = menuButton._icon != null ? menuButton._icon.sprite : null;
                if (sprite != null &&
                    string.Equals(sprite.name, "StopTape", StringComparison.OrdinalIgnoreCase))
                {
                    return child;
                }
            }
            else
            {
                var caption = menuButton._text != null ? menuButton._text.text : null;
                if (caption != null &&
                    caption.TrimStart().StartsWith("STOP", StringComparison.OrdinalIgnoreCase))
                {
                    return child;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// One row of small buttons under Pause/Resume: 25%, 50%, 75% and 100%.
    /// The buttons are copies of the menu's own button template, so they look
    /// like the other entries. The row is removed before the menu is built again.
    /// </summary>
    private static void EnsureVolumeRow(InteractionButtonsContainer owner, RectTransform container, Transform stop)
    {
        try
        {
            RecorderPause.DropVolumeRow();

            var template = owner != null ? owner._buttonTemplate : null;
            if (template == null)
            {
                Diag.Once("[SPTapes] recorder menu: no button template, volume row skipped");
                return;
            }

            var height = ButtonHeight(template);
            var rowObject = new GameObject("JukeboxVolumeRow");
            var row = rowObject.AddComponent<RectTransform>();
            row.SetParent(container, false);

            var rowElement = rowObject.AddComponent<LayoutElement>();
            rowElement.minHeight = height;
            rowElement.preferredHeight = height;
            rowElement.flexibleHeight = 0f;
            rowElement.flexibleWidth = 1f;

            var layout = rowObject.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = 4f;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = true;

            var steps = RecorderPause.VolumeSteps;
            for (var i = 0; i < steps.Length; i++)
            {
                var step = steps[i];
                var button = UnityEngine.Object.Instantiate(template, row);
                if (button == null)
                {
                    continue;
                }

                button.Show(step + "%", null, null, RecorderPause.VolumeCallback(step), null, false, true);
                FitVolumeLabel(button);

                var element = button.GetComponent<LayoutElement>();
                if (element == null)
                {
                    element = button.gameObject.AddComponent<LayoutElement>();
                }

                element.ignoreLayout = false;
                element.minWidth = 0f;
                element.preferredWidth = 1f;
                element.flexibleWidth = 1f;
                element.minHeight = 0f;
                element.preferredHeight = height;
                element.flexibleHeight = 0f;

                var group = button._canvasGroup;
                if (group != null)
                {
                    group.alpha = step == RecorderPause.VolumePercent ? 1f : 0.5f;
                }

                button.gameObject.SetActive(true);
            }

            if (stop != null && SameParent(row, stop))
            {
                row.SetSiblingIndex(stop.GetSiblingIndex());
            }

            RecorderPause.SetVolumeRow(rowObject);
            LayoutRebuilder.ForceRebuildLayoutImmediate(container);
            Diag.Once(
                $"[SPTapes] recorder menu: volume row added ({steps.Length} steps, current {RecorderPause.VolumePercent}%)");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] recorder menu: volume row failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The menu caption is sized for a full-width row with an icon. In a small
    /// step button that text starts at the icon side and runs past the button,
    /// so the text is centered in the whole button and shrinks until it fits.
    /// </summary>
    private static void FitVolumeLabel(SimpleContextMenuButton button)
    {
        try
        {
            var menuButton = button != null ? button.TryCast<ContextMenuButton>() : null;
            var label = menuButton != null ? menuButton._text : null;
            if (label == null)
            {
                return;
            }

            label.alignment = TMPro.TextAlignmentOptions.Center;
            label.margin = Vector4.zero;

            // The caption lives in the template's icon-style text area. Move it
            // straight under the button and stretch it over the whole button, so
            // the centered text uses the full width of the small step button.
            var rect = label.rectTransform;
            rect.SetParent(button.transform, false);
            rect.SetAsLastSibling();

            // The button root has its own layout group for the icon row. Without
            // this it places the caption at the left edge and ignores the stretch.
            var textLayout = label.GetComponent<LayoutElement>();
            if (textLayout == null)
            {
                textLayout = label.gameObject.AddComponent<LayoutElement>();
            }

            textLayout.ignoreLayout = true;

            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(1f, 0f);
            rect.offsetMax = new Vector2(-1f, 0f);

            label.enableAutoSizing = true;
            label.fontSizeMin = 7f;
            label.fontSizeMax = 10.5f;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] recorder menu: volume label fit failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static float ButtonHeight(SimpleContextMenuButton template)
    {
        try
        {
            var element = template.GetComponent<LayoutElement>();
            if (element != null && element.preferredHeight > 0f)
            {
                return element.preferredHeight;
            }

            var rect = template.GetComponent<RectTransform>();
            if (rect != null && rect.rect.height > 0f)
            {
                return rect.rect.height;
            }
        }
        catch
        {
            // Use the default row height below.
        }

        return 28f;
    }

    private static bool SameParent(Transform left, Transform right)
    {
        var a = left.parent;
        var b = right.parent;
        return a != null && b != null && a.GetInstanceID() == b.GetInstanceID();
    }
}

/// <summary>
/// The menu is rebuilt on every right click, and the old button pool walks the
/// container children. The volume row is detached first so the pool never sees
/// it; the row is then built again with the new menu.
/// </summary>
[HarmonyPatch(typeof(InteractionButtonsContainer), nameof(InteractionButtonsContainer.Show))]
internal static class RecorderMenuShowHook
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        RecorderPause.DropVolumeRow();
    }
}
