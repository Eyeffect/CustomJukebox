using System;

using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using BepInEx.Logging;

using HarmonyLib;
using Il2CppInterop.Runtime.Injection;

using UnityEngine;

namespace CustomJukebox.Client;

[BepInPlugin("com.eye.customjukebox", "Custom Jukebox", "1.3.1")]
public class JukeboxPlugin : BasePlugin
{
    internal static ConfigEntry<bool> PlayFallback;
    internal static ConfigEntry<int> MaxCachedMegabytes;
    internal static ConfigEntry<int> VolumePercent;

    public override void Load()
    {
        PlayFallback = Config.Bind(
            "General",
            "PlayFallback",
            true,
            "If the game does not resolve a mod tape's audio through AudioTapesCollection, assign the clip to the recorder AudioSource directly.");

        MaxCachedMegabytes = Config.Bind(
            "Audio",
            "MaxCachedMegabytes",
            512,
            "Memory budget for decoded tape audio in megabytes. Least recently used tapes are released when it is exceeded; 0 keeps every decoded clip in memory.");

        VolumePercent = Config.Bind(
            "Audio",
            "VolumePercent",
            100,
            "Playback volume of a mod tape on the recorder, in percent (25, 50, 75 or 100). The recorder click menu sets the same value.");

        RecorderPause.VolumePercent = Mathf.Clamp(VolumePercent.Value, 0, 100);

        TrackCache.MaxCacheBytes = Math.Max(0, MaxCachedMegabytes.Value) * 1024L * 1024L;

        TrackCache.Log = Log;
        TrackCache.TracksFolder = System.IO.Path.Combine(BepInEx.Paths.PluginPath, "CustomJukebox", "tracks");
        System.IO.Directory.CreateDirectory(TrackCache.TracksFolder);

        ClassInjector.RegisterTypeInIl2Cpp<JukeboxBehaviour>();

        var host = new GameObject("CustomJukebox");
        UnityEngine.Object.DontDestroyOnLoad(host);
        host.AddComponent<JukeboxBehaviour>();

        Harmony.CreateAndPatchAll(typeof(AudioTapesCollectionPatch), "com.eye.customjukebox");

        foreach (var patch in new[]
        {
            typeof(FindTapesInventoryPatch),
            typeof(RecorderPanelShowDecodeHook),
            typeof(UiRecorderPlayHook),
            typeof(UiRecorderStopHook),
            typeof(ItemFactoryCaptureHook),
            typeof(InventoryScreenStampHook),
            typeof(RecorderHandlerCassetteHook),
            typeof(RaidPlayTapeHook),
            typeof(PlayerSessionEndHook),
            typeof(LocalPlayerSessionEndHook),
            typeof(PlayTapeDiagnostics),
            typeof(RecorderPanelPlayDiag),
            typeof(TapeLocalizedNameByIdPatch),
            typeof(TapeLocalizedShortNameByIdPatch),
            typeof(TapeLocalizedValuePatch),
            typeof(RaidInventoryAudioDiag),
            typeof(RecorderHandsTapeObjectHook),
            typeof(StudyProgressGuardPatch),
            typeof(RecorderDropTargetPatch),
            typeof(RecorderDropSourcePatch),
            typeof(RecorderStopOperationHook),
            typeof(RecorderContextMenuPatch),
            typeof(TapeProgressViewHook),
            typeof(TapeProgressStopEventHook),
            typeof(RecorderPauseStopRecorderHook),
            typeof(RecorderContextButtonPatch),
            typeof(RecorderMenuShowHook),
            typeof(RecorderPauseKeyHook),
            typeof(RecorderPauseKeyTranslatorHook),
            typeof(RecorderPausePlayerKeyHook),
            typeof(RecorderPauseUserStopHook),
            typeof(LabelCreateItemHook),
            typeof(LabelCreateItemCameraHook)
        })
        {
            try
            {
                Harmony.CreateAndPatchAll(patch, "com.eye.customjukebox");
            }
            catch (Exception ex)
            {
                Log.LogWarning($"[Jukebox] patch {patch.Name} not applied: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Log.LogInfo($"[Jukebox] loaded, tracks folder: {TrackCache.TracksFolder}");

        // The log BepInEx keeps is rewritten across launches, so the build marker
        // goes to the mod's own log as well: it says which build answered a test.
        Diag.Always(
            $"[Jukebox] {Diag.Build}: tape drop, carried tape playback, raid pause/resume, tape labels, recorder volume");
    }
}

public class JukeboxBehaviour : MonoBehaviour
{
    private float _nextKeep;

    public JukeboxBehaviour(IntPtr ptr) : base(ptr)
    {
    }

    private void Start()
    {
        Watchdog.Start();
        TrackCache.Scan();
    }

    private void Update()
    {
        Diag.Stage = "poll";
        TrackCache.Poll();

        Diag.Stage = "study";
        RecorderStudyGuard.Tick();

        Diag.Stage = "drop";
        RecorderDrop.Tick();

        Diag.Stage = "bay";
        CassetteBay.Tick();

        Diag.Stage = "raid";
        RaidDeck.Tick();

        Diag.Stage = "pause";
        RecorderPause.Tick();

        // Reports go out on their own thread; this keeps it alive and replays a
        // journal the previous run could not send.
        Diag.Stage = "tapes";
        HeldTapeState.Tick();

        // Raid scenes can rebuild the tape collection, and a clip that is missing
        // from its list cannot be played even when GetAudioClip would answer.
        if (UnityEngine.Time.time >= _nextKeep)
        {
            _nextKeep = UnityEngine.Time.time + 2f;
            Diag.Stage = "keep";
            TrackCache.KeepRegistered();
        }

        Diag.Stage = "idle";
    }
}
