using System;

using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using BepInEx.Logging;

using HarmonyLib;
using Il2CppInterop.Runtime.Injection;

using UnityEngine;

namespace CustomJukebox.Client;

[BepInPlugin("com.eye.customjukebox", "Custom Jukebox", "1.2.0")]
public class JukeboxPlugin : BasePlugin
{
    internal static ConfigEntry<bool> PlayFallback;
    internal static ConfigEntry<int> MaxCachedMegabytes;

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
            typeof(InsertTapeDecodeHook),
            typeof(RecorderPanelShowDecodeHook),
            typeof(UiRecorderPlayHook),
            typeof(UiRecorderStopHook),
            typeof(RaidStopHook),
            typeof(ItemFactoryCaptureHook),
            typeof(RecorderHandlerCassetteHook),
            typeof(RecorderListCassetteHook),
            typeof(RecorderPlayCassetteHook),
            typeof(RaidEndCassetteHook),
            typeof(RaidDisposeCassetteHook),
            typeof(RaidPlayTapeHook),
            typeof(PlayTapeDiagnostics),
            typeof(InventoryPlayTapeDiag),
            typeof(RecorderPanelShowDiag),
            typeof(RecorderPanelPlayDiag),
            typeof(RecorderPanelSoundDiag),
            typeof(RaidPlaybackDiag),
            typeof(RaidTapePanelDiag),
            typeof(RaidInventoryAudioDiag),
            typeof(LocalizedTextDiag),
            typeof(TapeDescriptionDiag),
            typeof(StudyProgressGuardPatch)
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
    }
}

public class JukeboxBehaviour : MonoBehaviour
{
    private float _nextKeep;

    public JukeboxBehaviour(IntPtr ptr) : base(ptr)
    {
    }

    private void Start() => TrackCache.Scan();

    private void Update()
    {
        TrackCache.Poll();
        RecorderStudyGuard.Tick();
        CassetteBay.Tick();
        RaidDeck.Tick();

        // Raid scenes can rebuild the tape collection, and a clip that is missing
        // from its list cannot be played even when GetAudioClip would answer.
        if (UnityEngine.Time.time >= _nextKeep)
        {
            _nextKeep = UnityEngine.Time.time + 2f;
            TrackCache.KeepRegistered();
        }
    }
}
