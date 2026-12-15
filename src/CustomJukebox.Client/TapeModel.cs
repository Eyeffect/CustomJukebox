using System;
using System.Collections.Generic;

using Comfort.Common;

using Diz.DependencyManager;
using Diz.Resources;

using EFT;
using EFT.InventoryLogic;
using EFT.UI;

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
///
/// Everything here is scoped to one assets system. The hideout and the raid each
/// have their own, and a bundle retained in one is not loaded in the other, so
/// the bookkeeping is dropped as soon as the instance changes - not only when a
/// raid ends. A play that failed even with the bundle in place is remembered for
/// the rest of that scene, so the mod never walks back into the aborted hands
/// setup that used to spam null references.
/// </summary>
internal static class TapeModel
{
    /// <summary>Bundles already retained on the current assets system.</summary>
    private static readonly HashSet<string> Asked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The retain tokens. A token is what keeps the bundle loaded; it is
    /// released when the scene changes, never merely forgotten.
    /// </summary>
    private static readonly List<DependencyGraph<IEasyBundle>.Token> Tokens = new();

    /// <summary>The assets system the bookkeeping above belongs to.</summary>
    private static IEasyAssets _assets;

    /// <summary>
    /// Set when the vanilla hands setup threw even though the bundle was loaded.
    /// The tape object stays skipped for the rest of the scene: a second attempt
    /// would abort the setup again, which is what leaves the player's mouse look
    /// dead.
    /// </summary>
    private static bool _vanillaFailed;

    internal static bool VanillaFailed => _vanillaFailed;

    /// <summary>
    /// Asks the scene's assets system for the bundles the tape's model needs.
    /// Safe to call repeatedly: each bundle is retained once per scene, and only
    /// when the hands animation can actually run.
    /// </summary>
    internal static void Preload(Item tape)
    {
        try
        {
            if (tape == null)
            {
                return;
            }

            if (!HandsPossible())
            {
                // Stash and hideout never take the recorder into the hands, so
                // loading a model bundle there would only cost memory.
                return;
            }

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

            Adopt(assets);

            var wanted = new Il2CppSystem.Collections.Generic.List<string>();
            var added = new List<string>();
            foreach (var key in keys)
            {
                if (!Asked.Contains(key))
                {
                    wanted.Add(key);
                    added.Add(key);
                }
            }

            if (wanted.Count == 0)
            {
                return;
            }

            var token = assets.Retain(wanted, null, null);
            if (token == null)
            {
                // Nothing was retained, so nothing is marked: the next attempt
                // asks again instead of the tape staying modelless.
                Diag.Once("[Jukebox] tape model: the assets system returned no token");
                return;
            }

            Tokens.Add(token);
            foreach (var key in added)
            {
                Asked.Add(key);
            }

            Diag.Always(
                $"[Jukebox] tape model: retained {wanted.Count} bundle(s): " +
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

    /// <summary>
    /// Records that the vanilla hands setup threw for a mod tape, so the object
    /// is skipped from here on.
    /// </summary>
    internal static void NoteVanillaFailure(string tapeId)
    {
        if (_vanillaFailed)
        {
            return;
        }

        _vanillaFailed = true;
        Diag.Warn(
            $"[Jukebox] the hands setup threw for tape {CassetteBay.Short(tapeId)} even with its bundle: " +
            "the hands object is skipped for the rest of the scene");
    }

    /// <summary>Releases the retain tokens and drops the bookkeeping.</summary>
    internal static void ForgetScene()
    {
        var released = ReleaseTokens();

        Asked.Clear();
        _assets = null;
        _vanillaFailed = false;

        if (released > 0)
        {
            Diag.Always($"[Jukebox] released {released} tape model token(s) with the scene");
        }
    }

    private static void Adopt(IEasyAssets assets)
    {
        if (_assets != null && Same(_assets, assets))
        {
            return;
        }

        if (_assets != null)
        {
            var released = ReleaseTokens();
            Diag.Always(
                $"[Jukebox] tape model: new scene, released {released} token(s) from the previous one");
        }

        _assets = assets;
        Asked.Clear();
        _vanillaFailed = false;
    }

    private static int ReleaseTokens()
    {
        var released = 0;

        foreach (var token in Tokens)
        {
            try
            {
                token.Release();
                released++;
            }
            catch
            {
                // A token from a torn-down graph is already gone.
            }
        }

        Tokens.Clear();
        return released;
    }

    private static bool Same(IEasyAssets left, IEasyAssets right)
    {
        try
        {
            return left.Pointer == right.Pointer;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// False while the game is in the stash or the hideout, where the recorder is
    /// opened from the panel and never from the hands.
    /// </summary>
    private static bool HandsPossible()
    {
        try
        {
            var context = ItemUiContext.Instance;
            var owner = context != null ? context._inventoryController : null;

            // No UI context yet: ask anyway, a stray load is cheaper than a tape
            // that cannot be seen.
            return owner == null || RaidDeck.InRaid(owner);
        }
        catch
        {
            return true;
        }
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

    /// <summary>The assets system of the scene that is running, if any.</summary>
    private static IEasyAssets Assets()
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
