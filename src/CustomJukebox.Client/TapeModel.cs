using System;
using System.Collections.Generic;

using Comfort.Common;

using EFT;
using EFT.InventoryLogic;

namespace CustomJukebox.Client;

/// <summary>
/// A mod tape is a clone of a vanilla quest tape, so its world model lives in
/// that tape's bundle. A raid only loads the bundles of the items it starts
/// with, and a tape that travelled inside a recorder has no item of its own, so
/// the bundle is never loaded: the hands animation builds nothing and the
/// recorder shows no tape while it loads.
///
/// This keeps the carried tape's bundle retained from the moment the recorder
/// shows the tape, so the model exists by the time the player presses play.
/// The retention is scoped to the raid: the assets system drops it with the
/// scene, and the bookkeeping is cleared at the end of the raid.
/// </summary>
internal static class TapeModel
{
    /// <summary>Bundles already requested in this scene.</summary>
    private static readonly HashSet<string> Asked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The retain tokens. A token that is dropped releases its bundles again, so
    /// every one is held until the raid ends.
    /// </summary>
    private static readonly List<object> Tokens = new();

    /// <summary>
    /// Asks the raid's assets system for the bundles the tape's model needs.
    /// Safe to call repeatedly: each bundle is requested once per raid.
    /// </summary>
    internal static void Preload(Item tape)
    {
        try
        {
            var keys = Keys(tape);
            if (keys.Count == 0)
            {
                Diag.Once("[Jukebox] tape model: the tape has no prefab path");
                return;
            }

            var assets = Assets();
            if (assets == null)
            {
                Diag.Once("[Jukebox] tape model: no assets system in this scene");
                return;
            }

            var wanted = new Il2CppSystem.Collections.Generic.List<string>();
            foreach (var key in keys)
            {
                if (Asked.Add(key))
                {
                    wanted.Add(key);
                }
            }

            if (wanted.Count == 0)
            {
                return;
            }

            var token = assets.Retain(wanted, null, null);
            if (token != null)
            {
                Tokens.Add(token);
            }

            Diag.Always(
                $"[Jukebox] tape model: asked the raid for {wanted.Count} bundle(s): " +
                string.Join(", ", wanted.ToArray()));
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] tape model request failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// True when every bundle the tape's model needs is loaded, so the hands
    /// animation can build the tape instead of failing on a missing bundle.
    /// </summary>
    internal static bool IsLoaded(Item tape)
    {
        try
        {
            var keys = Keys(tape);
            if (keys.Count == 0)
            {
                return false;
            }

            var assets = Assets();
            if (assets == null)
            {
                return false;
            }

            foreach (var key in keys)
            {
                if (!assets.IsAssetLoaded(key))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] tape model check failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Drops the bookkeeping at the end of a raid.</summary>
    internal static void ForgetScene()
    {
        if (Asked.Count > 0 || Tokens.Count > 0)
        {
            Diag.Always(
                $"[Jukebox] released {Tokens.Count} tape model token(s) at the end of the raid");
        }

        Asked.Clear();
        Tokens.Clear();
    }

    /// <summary>The bundle paths of everything the tape's model is built from.</summary>
    private static List<string> Keys(Item tape)
    {
        var keys = new List<string>();

        try
        {
            var template = tape?.Template;
            if (template == null)
            {
                return keys;
            }

            foreach (var resource in template.AllResources)
            {
                var path = resource.path;
                if (!string.IsNullOrEmpty(path) && !keys.Contains(path))
                {
                    keys.Add(path);
                }
            }
        }
        catch
        {
            // A released wrapper means no model either way.
        }

        return keys;
    }

    /// <summary>The assets system of the raid that is running, if any.</summary>
    private static Diz.Resources.IEasyAssets Assets()
    {
        try
        {
            var world = Singleton<GameWorld>.Instance;
            return world != null ? world.ObjectsFactory?.EasyAssets : null;
        }
        catch
        {
            return null;
        }
    }
}
