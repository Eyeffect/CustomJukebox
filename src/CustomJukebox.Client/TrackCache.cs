using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using BepInEx.Logging;

using CommonAssets.Scripts.Audio;

using CustomJukebox.Audio;

using Il2CppInterop.Runtime.InteropTypes.Arrays;

using UnityEngine;

namespace CustomJukebox.Client;

/// <summary>
/// Indexes the tracks folder and decodes audio on demand.
///
/// Decoding everything at startup is fine for a handful of files but a folder
/// with a real playlist would hold hundreds of megabytes of samples forever.
/// Instead every file is only indexed (id -> path); a clip is built when the
/// tape is about to be played, and the cache keeps a bounded amount of audio.
/// Least recently used clips are released once the budget is exceeded.
/// </summary>
internal static class TrackCache
{
    internal static ManualLogSource Log;
    internal static string TracksFolder;

    /// <summary>Soft memory budget for decoded audio. 0 keeps every clip.</summary>
    internal static long MaxCacheBytes = 512L * 1024 * 1024;

    private static readonly Dictionary<string, AudioClip> Clips = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> SourceFiles = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Titles = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Artists = new(StringComparer.Ordinal);

    /// <summary>
    /// Readable name for a tape: the audio tags ("Artist - Title") when the file
    /// carries them, the file name otherwise. The recorder panel otherwise shows
    /// the raw tape id.
    /// </summary>
    internal static string DisplayName(string tapeId)
    {
        if (string.IsNullOrEmpty(tapeId) || !SourceFiles.TryGetValue(tapeId, out var path))
        {
            return null;
        }

        var name = Names.TryGetValue(tapeId, out var tagged) && !string.IsNullOrEmpty(tagged)
            ? tagged
            : FileNameDisplay(path);

        return string.IsNullOrEmpty(name) ? null : name;
    }

    /// <summary>
    /// Name built from the file name. Used when the file has no tags, and to keep
    /// stamps written before tag naming resolvable. The same function builds the
    /// server's name, so a stamp written by either side resolves on both.
    /// </summary>
    private static string FileNameDisplay(string path) => TapeNaming.FileNameDisplay(path);

    /// <summary>
    /// Tag artist and title for a tape label. The title falls back to the file
    /// name, the artist stays null when the file has none.
    /// </summary>
    internal static bool TryGetLabel(string tapeId, out string artist, out string title)
    {
        artist = null;
        title = null;

        if (string.IsNullOrEmpty(tapeId) || !Titles.TryGetValue(tapeId, out var foundTitle)
            || string.IsNullOrEmpty(foundTitle))
        {
            return false;
        }

        title = foundTitle;
        if (Artists.TryGetValue(tapeId, out var foundArtist) && !string.IsNullOrEmpty(foundArtist))
        {
            artist = foundArtist;
        }

        return true;
    }

    /// <summary>
    /// Track id for a readable name. The recorder stores the name of the tape it
    /// holds, so the name has to lead back to the track when the item loads. A
    /// name shared by two tracks resolves to nothing instead of guessing.
    /// </summary>
    internal static string KeyForName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        string match = null;

        foreach (var pair in SourceFiles)
        {
            if (!HasName(pair.Key, pair.Value, name))
            {
                continue;
            }

            if (match != null)
            {
                Diag.Once($"[Jukebox] name '{name}' matches more than one track, leaving it unresolved");
                return null;
            }

            match = pair.Key;
        }

        return match;
    }

    /// <summary>
    /// True when the given name is this track's tag name or its file-name name.
    /// The forms with a trailing " Tape" are the stamps written before the suffix
    /// was dropped, so an older recorder keeps its tape.
    /// </summary>
    private static bool HasName(string tapeId, string path, string name)
    {
        var current = DisplayName(tapeId);
        var fileName = FileNameDisplay(path);

        return Matches(current, name)
            || Matches(current == null ? null : current + " Tape", name)
            || Matches(fileName, name)
            || Matches(fileName == null ? null : fileName + " Tape", name);
    }

    private static bool Matches(string candidate, string name) =>
        candidate != null && string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the tracks folder holds an audio file for this tape id.</summary>
    internal static bool HasTrack(string tapeId) =>
        !string.IsNullOrEmpty(tapeId) && SourceFiles.ContainsKey(tapeId);

    /// <summary>
    /// Full track key for a shortened one (the beginning of a key), when exactly
    /// one indexed track matches. A recorder stamp has to fit the item tag's
    /// length limit, so it carries only the start of the key; an ambiguous
    /// prefix is treated as unknown instead of guessing.
    /// </summary>
    internal static string TrackForShortKey(string shortKey)
    {
        if (string.IsNullOrEmpty(shortKey) || shortKey.Length >= 24)
        {
            return null;
        }

        foreach (var c in shortKey)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return null;
            }
        }

        string match = null;

        foreach (var tapeId in SourceFiles.Keys)
        {
            var key = tapeId.Substring(SharedIds.TapePrefix.Length);
            if (!key.StartsWith(shortKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (match != null)
            {
                return null;
            }

            match = key;
        }

        return match;
    }

    private static readonly Dictionary<string, float> LastUsed = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Pending = new(StringComparer.Ordinal);
    private static readonly List<PendingLoad> Queue = new();

    // The collection the game actually calls GetAudioClip on. The static
    // AudioTapesCollection._instance is not always the object that plays tapes in
    // a raid, so the clips are pushed into this instance as well.
    private static AudioTapesCollection _collection;

    // Tape that is playing right now; never evicted while it plays.
    private static string _playingTapeId;

    // Only one file is decoded at a time: a single 5 minute stereo track is ~100 MB
    // of float samples, and decoding a whole folder in parallel would spike memory
    // hard on the loading screen.
    private static PendingLoad _current;

    private static readonly string[] Supported = { ".mp3", ".wav", ".flac", ".m4a", ".wma" };

    private const int MaxMinutes = 20;

    private sealed class PendingLoad
    {
        public string Key;
        public string File;
        public string Path;
        public Task<DecodedAudio> Job;
    }

    internal static void Scan()
    {
        foreach (var clip in Clips.Values)
        {
            try
            {
                if (clip != null)
                {
                    UnityEngine.Object.Destroy(clip);
                }
            }
            catch
            {
                // clip already gone
            }
        }

        Clips.Clear();
        SourceFiles.Clear();
        Names.Clear();
        Titles.Clear();
        Artists.Clear();
        LastUsed.Clear();
        Pending.Clear();
        Queue.Clear();
        _current = null;
        _playingTapeId = null;
        _collection = null;

        if (string.IsNullOrEmpty(TracksFolder) || !Directory.Exists(TracksFolder))
        {
            Log?.LogWarning($"[Jukebox] tracks folder missing: {TracksFolder}");
            return;
        }

        var files = Directory.GetFiles(TracksFolder)
            .Where(f => Supported.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var tapeId = SharedIds.TapeIdFor(name);
            SourceFiles[tapeId] = file;

            // The tape is named after its tags, the same strings the server puts
            // in the item locale, so the client and the server say the same name.
            var tags = AudioTagsReader.Read(file);
            var naming = TapeNaming.Resolve(file, tags);

            // Label lines keep the file-name fallback for the title too.
            if (!string.IsNullOrEmpty(naming.Title))
            {
                Titles[tapeId] = naming.Title;
            }

            if (!string.IsNullOrEmpty(naming.Artist))
            {
                Artists[tapeId] = naming.Artist;
            }

            if (tags.Title == null && tags.Artist == null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(naming.Display))
            {
                Names[tapeId] = naming.Display;
            }
        }

        Log?.LogInfo(
            $"[Jukebox] indexed {SourceFiles.Count} track(s), " +
            $"{Names.Count} named from tags, in {TracksFolder}");
    }

    /// <summary>
    /// Queues a decode. <paramref name="urgent"/> puts the request at the front:
    /// use it whenever the player is waiting (inserting or starting a tape).
    /// Warm requests are ignored once the cache is already full, so opening the
    /// recorder list does not decode the whole folder for nothing.
    /// </summary>
    internal static void RequestDecode(string tapeId, bool urgent = false)
    {
        if (string.IsNullOrEmpty(tapeId)
            || !tapeId.StartsWith(SharedIds.TapePrefix, StringComparison.Ordinal))
        {
            return;
        }

        if (Clips.TryGetValue(tapeId, out var cached) && IsValid(cached))
        {
            Touch(tapeId);
            return;
        }

        if (Pending.Contains(tapeId))
        {
            if (urgent)
            {
                Promote(tapeId);
            }

            return;
        }

        if (!SourceFiles.TryGetValue(tapeId, out var path) || !File.Exists(path))
        {
            return;
        }

        if (!urgent && CacheBytes() >= MaxCacheBytes && MaxCacheBytes > 0)
        {
            return;
        }

        Pending.Add(tapeId);

        var load = new PendingLoad
        {
            Key = tapeId,
            File = Path.GetFileName(path),
            Path = path
        };

        if (urgent)
        {
            Queue.Insert(0, load);
        }
        else
        {
            Queue.Add(load);
        }

        Diag.Always($"[Jukebox] decoding {load.File} -> {tapeId}{(urgent ? " (playback)" : string.Empty)}");
    }

    private static void Promote(string tapeId)
    {
        for (var i = 0; i < Queue.Count; i++)
        {
            if (Queue[i].Key != tapeId)
            {
                continue;
            }

            if (i > 0)
            {
                var load = Queue[i];
                Queue.RemoveAt(i);
                Queue.Insert(0, load);
            }

            return;
        }
    }

    private static void Touch(string tapeId) => LastUsed[tapeId] = UnityEngine.Time.time;

    internal static void NotePlaying(string tapeId)
    {
        if (string.IsNullOrEmpty(tapeId))
        {
            return;
        }

        _playingTapeId = tapeId;
        Touch(tapeId);
    }

    internal static void NoteStopped() => _playingTapeId = null;

    internal static void Poll()
    {
        if (_current == null)
        {
            if (Queue.Count == 0)
            {
                return;
            }

            _current = Queue[0];
            Queue.RemoveAt(0);
            var path = _current.Path;
            _current.Job = Task.Run(() => NativeAudio.Decode(path));
            return;
        }

        if (!_current.Job.IsCompleted)
        {
            return;
        }

        var pending = _current;
        _current = null;
        Pending.Remove(pending.Key);

        if (pending.Job.IsFaulted)
        {
            var error = pending.Job.Exception?.GetBaseException().Message;
            Log?.LogError($"[Jukebox] failed to decode {pending.File}: {error}");
            Diag.Warn($"[Jukebox] failed to decode {pending.File}: {error}");
            return;
        }

        var decoded = pending.Job.Result;
        if (decoded == null || decoded.Error != null || decoded.Samples == null || decoded.Samples.Length == 0)
        {
            Log?.LogError($"[Jukebox] failed to decode {pending.File}: {decoded?.Error ?? "no samples"}");
            Diag.Warn($"[Jukebox] failed to decode {pending.File}: {decoded?.Error ?? "no samples"}");
            return;
        }

        TryBuildClip(pending, decoded);
    }

    /// <summary>
    /// Builds the clip for one decoded file and puts it in the cache. Returns
    /// false when the samples cannot be used.
    /// </summary>
    private static bool TryBuildClip(PendingLoad pending, DecodedAudio decoded)
    {
        if (pending == null || decoded == null || decoded.Error != null
            || decoded.Samples == null || decoded.Samples.Length == 0)
        {
            return false;
        }

        try
        {
            var channels = decoded.Channels;
            var frames = decoded.Samples.Length / channels;

            // A full-length clip is held as float samples twice (managed array +
            // il2cpp array) plus Unity's own copy, so cap the length to keep a
            // long mix from exhausting memory mid-raid.
            var maxFrames = decoded.SampleRate * 60 * MaxMinutes;
            if (frames > maxFrames)
            {
                Log?.LogWarning(
                    $"[Jukebox] {pending.File} is longer than {MaxMinutes} min, playing the first {MaxMinutes} min only");

                frames = maxFrames;
                var trimmed = new float[frames * channels];
                Array.Copy(decoded.Samples, trimmed, trimmed.Length);
                decoded.Samples = trimmed;
            }

            var clip = AudioClip.Create(pending.Key, frames, channels, decoded.SampleRate, false);
            if (clip == null)
            {
                Log?.LogError($"[Jukebox] AudioClip.Create returned null for {pending.File}");
                return false;
            }

            // Entering a raid runs an unused-asset sweep, and that sweep destroys
            // runtime clips that no native object points at yet. The tape then
            // reports length 0 and the recorder refuses it, so keep it pinned.
            clip.hideFlags = HideFlags.DontUnloadUnusedAsset;

            clip.SetData((Il2CppStructArray<float>)decoded.Samples, 0);

            Clips[pending.Key] = clip;
            Touch(pending.Key);
            RegisterAllWithGame(null);

            Diag.Always(
                $"[Jukebox] ready: {pending.File} -> {pending.Key} " +
                $"({clip.length:F1}s, {decoded.SampleRate} Hz, {channels} ch)");

            EnforceBudget();
            return true;
        }
        catch (Exception ex)
        {
            Log?.LogError($"[Jukebox] failed to build AudioClip for {pending.File}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Decodes a tape on the calling thread. Used at the exact moment playback
    /// is requested, where returning nothing would mean a silent tape: the
    /// recorder resolves its clip inside that call, so it cannot wait. The
    /// common path (insert -> press) already decoded in the background, so this
    /// only blocks when a tape is played immediately after being selected.
    /// </summary>
    internal static bool DecodeNow(string tapeId, string reason, int waitMs = 5000)
    {
        if (string.IsNullOrEmpty(tapeId))
        {
            return false;
        }

        if (Clips.TryGetValue(tapeId, out var cached) && IsValid(cached))
        {
            Touch(tapeId);
            return true;
        }

        if (!SourceFiles.TryGetValue(tapeId, out var path) || !File.Exists(path))
        {
            return false;
        }

        var started = UnityEngine.Time.realtimeSinceStartup;

        try
        {
            PendingLoad load = null;

            if (_current != null && _current.Key == tapeId)
            {
                load = _current;
                _current = null;
            }
            else
            {
                for (var i = 0; i < Queue.Count; i++)
                {
                    if (Queue[i].Key != tapeId)
                    {
                        continue;
                    }

                    load = Queue[i];
                    Queue.RemoveAt(i);
                    break;
                }
            }

            Pending.Remove(tapeId);

            if (load?.Job != null && !load.Job.IsCompleted)
            {
                if (!load.Job.Wait(waitMs))
                {
                    Queue.Insert(0, load);
                    Pending.Add(tapeId);
                    Log?.LogWarning($"[Jukebox] {tapeId} is still decoding, try again in a moment");
                    Diag.Always($"[Jukebox] {CassetteBay.Short(tapeId)} is still decoding, try again in a moment");
                    return false;
                }
            }

            DecodedAudio decoded;
            if (load?.Job != null && load.Job.IsCompletedSuccessfully)
            {
                decoded = load.Job.Result;
            }
            else
            {
                decoded = NativeAudio.Decode(path);
            }

            load ??= new PendingLoad
            {
                Key = tapeId,
                File = Path.GetFileName(path),
                Path = path
            };

            if (!TryBuildClip(load, decoded))
            {
                return false;
            }

            var elapsed = (int)((UnityEngine.Time.realtimeSinceStartup - started) * 1000f);
            Log?.LogInfo(
                $"[Jukebox] decoded {load.File} on demand for {reason} in {elapsed} ms");
            Diag.Always(
                $"[Jukebox] decoded {load.File} on demand for {reason} in {elapsed} ms");
            return true;
        }
        catch (Exception ex)
        {
            Log?.LogError($"[Jukebox] on-demand decode of {tapeId} failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// A clip survives a scene change only while it is healthy. Querying a clip
    /// that the engine released returns a zero length (or throws), so every
    /// lookup validates before handing the clip to the recorder.
    /// </summary>
    internal static bool IsValid(AudioClip clip)
    {
        if (clip == null)
        {
            return false;
        }

        try
        {
            return clip.length > 0f;
        }
        catch
        {
            return false;
        }
    }

    private static string NameOf(AudioClip clip)
    {
        if (clip == null)
        {
            return null;
        }

        try
        {
            return clip.name;
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryGet(string tapeId, out AudioClip clip)
    {
        if (!string.IsNullOrEmpty(tapeId)
            && Clips.TryGetValue(tapeId, out clip)
            && IsValid(clip))
        {
            Touch(tapeId);
            return true;
        }

        clip = null;

        if (!string.IsNullOrEmpty(tapeId))
        {
            // Playback needs the clip now; decode it at the front of the queue.
            RequestDecode(tapeId, true);
        }

        return false;
    }

    /// <summary>
    /// Adds a decoded clip to the game's own tape collection, named after the
    /// TapeID. The recorder resolves a tape's audio by searching that list, and
    /// it also uses the list to decide whether a tape is playable at all, so the
    /// clip must be present and not only reachable through the GetAudioClip patch.
    /// </summary>
    internal static void RegisterWithGame(AudioClip clip, AudioTapesCollection collection)
    {
        if (clip == null || collection == null || !IsValid(clip))
        {
            return;
        }

        try
        {
            var clips = collection._clips;
            if (clips == null)
            {
                Diag.Once($"[Jukebox] tape collection has no clip list yet ({NameOf(clip)})");
                return;
            }

            var name = NameOf(clip);

            // A dead entry with the same name must be replaced, otherwise the
            // list still points at the clip the engine released.
            for (var i = clips.Count - 1; i >= 0; i--)
            {
                var existing = clips[i];
                if (existing == null)
                {
                    clips.RemoveAt(i);
                    continue;
                }

                if (NameOf(existing) != name)
                {
                    continue;
                }

                if (IsValid(existing))
                {
                    return;
                }

                clips.RemoveAt(i);
            }

            clips.Add(clip);
            Log?.LogInfo($"[Jukebox] registered clip with AudioTapesCollection: {name} (now {clips.Count})");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] could not register {NameOf(clip)} with AudioTapesCollection: {ex.Message}");
        }
    }

    /// <summary>
    /// Pushes every decoded clip into the collection. Pass the instance the game
    /// just used when it is known, otherwise the last instance seen or the static
    /// singleton. Cheap enough to repeat: an existing clip is detected by name.
    /// </summary>
    internal static void RegisterAllWithGame(AudioTapesCollection collection)
    {
        if (collection != null)
        {
            _collection = collection;
        }

        var targets = Targets();

        if (targets.Count == 0)
        {
            Diag.Once("[Jukebox] no AudioTapesCollection to register clips with yet");
            return;
        }

        foreach (var target in targets)
        {
            foreach (var pair in Clips)
            {
                if (IsValid(pair.Value))
                {
                    RegisterWithGame(pair.Value, target);
                }
                else
                {
                    // Lost to a scene load: decode again instead of keeping a
                    // clip that would play nothing.
                    Diag.Once($"[Jukebox] cached clip {pair.Key} went stale, queueing a re-decode");
                    RequestDecode(pair.Key);
                }
            }
        }
    }

    /// <summary>
    /// Forgets a collection that belonged to a scene that is gone. A destroyed
    /// ScriptableObject still has a managed wrapper, so holding one across a raid
    /// means reading <c>_clips</c> from freed native memory.
    /// </summary>
    internal static void ForgetScene()
    {
        _collection = null;
        _playingTapeId = null;
    }

    private static List<AudioTapesCollection> Targets()
    {
        var targets = new List<AudioTapesCollection>(2);

        // Unity's own null check: a destroyed ScriptableObject compares equal to
        // null, while a plain reference check would let it through and the field
        // read below would then use freed memory.
        if (_collection != null)
        {
            targets.Add(_collection);
        }

        var singleton = AudioTapesCollection._instance;
        if (singleton != null && !targets.Contains(singleton))
        {
            targets.Add(singleton);
        }

        return targets;
    }

    /// <summary>
    /// Drops a released clip from the game's lists. Leaving the dead wrapper in
    /// place would make the vanilla lookup walk over a destroyed object.
    /// </summary>
    private static void RemoveFromGame(string tapeId)
    {
        foreach (var target in Targets())
        {
            try
            {
                var clips = target._clips;
                if (clips == null)
                {
                    continue;
                }

                for (var i = clips.Count - 1; i >= 0; i--)
                {
                    var existing = clips[i];
                    if (existing == null || NameOf(existing) == tapeId)
                    {
                        clips.RemoveAt(i);
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.Warn($"[Jukebox] could not drop {tapeId} from AudioTapesCollection: {ex.Message}");
            }
        }
    }

    internal static void KeepRegistered()
    {
        RegisterAllWithGame(null);
        EnforceBudget();
    }

    private static long ClipBytes(AudioClip clip)
    {
        try
        {
            return (long)clip.samples * Math.Max(1, clip.channels) * 4L;
        }
        catch
        {
            return 0;
        }
    }

    private static long CacheBytes()
    {
        long total = 0;
        foreach (var pair in Clips)
        {
            if (IsValid(pair.Value))
            {
                total += ClipBytes(pair.Value);
            }
        }

        return total;
    }

    /// <summary>
    /// Releases least recently used clips while the cache is over budget. The
    /// playing tape is protected, as is anything used in the last 30 seconds,
    /// so a track that just started is never cut off.
    /// </summary>
    private static void EnforceBudget()
    {
        if (MaxCacheBytes <= 0 || Clips.Count == 0)
        {
            return;
        }

        var total = CacheBytes();
        if (total <= MaxCacheBytes)
        {
            return;
        }

        var now = UnityEngine.Time.time;

        var candidates = Clips
            .Where(pair => IsValid(pair.Value))
            .Where(pair => !string.Equals(pair.Key, _playingTapeId, StringComparison.Ordinal))
            .Where(pair => !LastUsed.TryGetValue(pair.Key, out var used) || now - used > 30f)
            .OrderBy(pair => LastUsed.TryGetValue(pair.Key, out var used) ? used : 0f)
            .ToList();

        foreach (var pair in candidates)
        {
            if (total <= MaxCacheBytes)
            {
                break;
            }

            var bytes = ClipBytes(pair.Value);
            Clips.Remove(pair.Key);
            LastUsed.Remove(pair.Key);
            total -= bytes;

            RemoveFromGame(pair.Key);

            try
            {
                UnityEngine.Object.Destroy(pair.Value);
            }
            catch
            {
                // already released
            }

            Log?.LogInfo(
                $"[Jukebox] released cached clip {pair.Key} ({bytes / (1024 * 1024)} MB), " +
                $"cache now {total / (1024 * 1024)} MB");
        }
    }
}
