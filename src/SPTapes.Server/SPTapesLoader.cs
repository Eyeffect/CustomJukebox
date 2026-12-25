using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using IOPath = System.IO.Path;
using System.Threading;
using System.Threading.Tasks;

using HarmonyLib;

using SPTapes.Audio;

using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Modding.Custom;

namespace SPTapes.Server;

public sealed class SPTapesConfig
{
    public string TracksPath { get; set; }
    public double Price { get; set; } = 15000;
}

/// <summary>
/// Scans the tracks folder and turns every audio file into a buyable tape
/// item in Ragman's assort.
/// </summary>
[Injectable(InjectionType.Singleton, 0)]
public class SPTapesLoader : IOnLoad
{
    private readonly CustomItemService _customItemService;
    private readonly TradersTable _tradersTable;
    private readonly TemplateTable _templateTable;
    private readonly LocaleTable _localeTable;
    private readonly ISptLogger<SPTapesLoader> _logger;

    private static readonly string[] Supported = { ".mp3", ".wav", ".flac", ".m4a", ".wma" };

    private const string TapeIdsFile = "tape-ids.txt";

    public SPTapesLoader(
        CustomItemService customItemService,
        TradersTable tradersTable,
        TemplateTable templateTable,
        LocaleTable localeTable,
        ISptLogger<SPTapesLoader> logger)
    {
        _customItemService = customItemService;
        _tradersTable = tradersTable;
        _templateTable = templateTable;
        _localeTable = localeTable;
        _logger = logger;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        // Mods load before profiles, so the patch is in place before SPT runs
        // its own "move quest items to the quest stash" migration.
        ApplyPatches();

        // The state file is read once, before any profile loads, so the first
        // apply of the session already sees what the recorders carry.
        try
        {
            HeldTapeState.Load();
        }
        catch (Exception ex)
        {
            _logger.Warning($"[SPTapes] tape state file could not be read: {ex.Message}");
        }

        try
        {
            LoadKnownTapeIds();
        }
        catch (Exception ex)
        {
            _logger.Warning($"[SPTapes] tape id list could not be read: {ex.Message}");
        }

        try
        {
            Run();
            SaveKnownTapeIds();
        }
        catch (Exception ex)
        {
            _logger.Error("[SPTapes] failed during load", ex);
        }

        return Task.CompletedTask;
    }

    private void ApplyPatches()
    {
        SPTapesTapeIds.Log = _logger;

        try
        {
            var harmony = new Harmony("com.eye.sptapes.server");
            harmony.PatchAll(typeof(QuestStashRoutingPatch));
            harmony.PatchAll(typeof(QuestStashPlacementPatch));
            harmony.PatchAll(typeof(ProfileTapeFixup));
            harmony.PatchAll(typeof(HeldTapeSaveHook));
        }
        catch (Exception ex)
        {
            _logger.Error("[SPTapes] could not apply the quest stash routing patch", ex);
        }
    }

    private void Run()
    {
        var config = LoadConfig();
        var tracks = config.TracksPath;

        // The profile fixup needs template sizes to find free stash cells.
        SPTapesTapeIds.Templates = _templateTable;
        Directory.CreateDirectory(tracks);

        var files = Directory.EnumerateFiles(tracks)
            .Where(f => Supported.Contains(IOPath.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => IOPath.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Every file in the folder counts as present, even when its template
        // cannot be made later. Only the files that are gone count as removed.
        foreach (var file in files)
        {
            SPTapesTapeIds.Register(SPTapesConst.TrackKey(IOPath.GetFileName(file)));
        }

        if (files.Count == 0)
        {
            _logger.Warning(
                $"[SPTapes] no audio files in {tracks} - no tapes added; owned tapes with missing files are removed");
            return;
        }

        var trader = _tradersTable.GetTrader(SPTapesConst.RagmanId);
        if (trader == null)
        {
            _logger.Error("[SPTapes] Ragman not found, tapes will not be purchasable", null);
            return;
        }

        var assort = trader.Assort;

        foreach (var file in files)
        {
            var fileName = IOPath.GetFileName(file);
            var itemId = SPTapesConst.TrackKey(fileName);
            var tapeId = SPTapesConst.TapeIdPrefix + itemId;

            // Title/artist/album come from the file's tags; the file name is only
            // the fallback. The id above is still derived from the file name, so
            // re-tagging a file never orphans a purchased tape.
            var tags = AudioTagsReader.Read(file);
            var naming = TapeNaming.Resolve(file, tags);
            var title = naming.Display;

            // The recorder stamp is the track name, so the server has to know the
            // same string the locale shows.
            SPTapesTrackNames.Register(itemId, title);

            var nameKey = itemId + " Name";
            var shortNameKey = itemId + " ShortName";
            var descriptionKey = itemId + " Description";

            var transcriptKey = "TapesText/" + tapeId;
            var subtitlesKey = "TapesSubs/" + tapeId;
            var transcript = $"{naming.Title} - custom tape.";
            var subtitleLines = BuildSubtitles(tapeId, naming.Title, transcript, tags);

            var details = new NewItemFromCloneDetails
            {
                ItemTplToClone = SPTapesConst.TapeTemplateFor(itemId),
                ParentId = SPTapesConst.OrdinaryParentId,
                NewId = itemId,
                NewItemName = "sptapes_" + itemId,
                OverrideProperties = new TemplateItemProperties
                {
                    // The client resolves item text through locale keys named
                    // "<tplId> Name/ShortName/Description", matching vanilla tapes.
                    Name = nameKey,
                    ShortName = shortNameKey,
                    Description = descriptionKey,
                    TapeID = tapeId,
                    Subtitles = subtitlesKey,
                    Transcript = transcriptKey,

                    // Never a quest item: empty condition lists keep the tape out of
                    // the quest stash so it can be inserted into the recorder.
                    QuestItem = false,
                    Personal = false,
                    QuestConditions = new List<QuestStatusCondition>(),
                    CompletableConditions = new List<CompletableCondition>(),
                    AllowBear = true,
                    AllowUsec = true,
                    AllowSavage = true,
                    QuestStashMaxCount = 0,
                    IsNotDeletableFromQuestStashAfterQuestComplete = false,

                    DiscardingBlock = false,
                    DiscardLimit = -1,
                    IsUndiscardable = false,
                    IsUnbuyable = false,
                    IsUnsaleable = false,
                    CanSellOnRagfair = false,
                    IsSpecialSlotOnly = false,
                    Unlootable = false,

                    Width = 1,
                    Height = 1,
                    StackMaxSize = 1,
                    StackObjectsCount = 1,
                    Weight = 0.065,
                    ExamineExperience = 10,
                    ExamineTime = 1,
                    ExaminedByDefault = true,
                    LootExperience = 100,
                    ItemSound = "item_plastic_generic"
                },
                Locales = new Dictionary<string, LocaleDetails>
                {
                    ["en"] = new() { Name = title, ShortName = Truncate(title, 12), Description = naming.Description },
                    ["ru"] = new() { Name = title, ShortName = Truncate(title, 12), Description = naming.Description }
                },
                AddToHandbook = true,
                HandbookParentId = SPTapesConst.TapeHandbookCategoryId,
                HandbookPriceRoubles = config.Price,
                AddToFleaPriceDb = false,
                AddToWeaponShelf = false
            };

            var result = _customItemService.CreateItemFromClone(details, typeof(SPTapesLoader).Assembly);
            if (result.Success)
            {
                MakeOrdinaryItem(itemId);
            }

            if (!result.Success)
            {
                _logger.Warning($"[SPTapes] could not create tape '{fileName}': {string.Join(", ", result.Errors ?? new List<string>())}");
                continue;
            }

            // The recorder accepts a tape only when the tape table knows it, so
            // every mod tape keeps its entry there. The entry carries the subtitle
            // timings and the locale keys of the tape.
            AddTapeData(itemId, subtitleLines);
            AddTapeLocales(tapeId, transcript, subtitleLines);
            AddToAssort(assort, itemId, config.Price);
        }
    }

    private sealed class TapeSubtitle
    {
        public string Key;
        public string Text;
        public float Start;
        public float End;
    }

    /// <summary>
    /// Every vanilla tape carries subtitle lines, and the recorder only offers
    /// tapes that it knows something about. Two short lines (the title and the
    /// transcript) give the tape a non-empty text track, which is also what the
    /// tape window shows.
    /// </summary>
    private static List<TapeSubtitle> BuildSubtitles(string tapeId, string title, string transcript, AudioTags tags)
    {
        var second = !string.IsNullOrEmpty(tags.Artist)
            ? (string.IsNullOrEmpty(tags.Album) ? tags.Artist : $"{tags.Artist} - {tags.Album}")
            : transcript;

        return new List<TapeSubtitle>
        {
            new()
            {
                Key = SPTapesConst.SubtitleKey(tapeId, 0),
                Text = title,
                Start = 0.5f,
                End = 4.5f
            },
            new()
            {
                Key = SPTapesConst.SubtitleKey(tapeId, 1),
                Text = second,
                Start = 5f,
                End = 9f
            }
        };
    }

    /// <summary>
    /// The recorder panel reads the tape's subtitle and transcript metadata from
    /// the tape list. The entry mirrors the vanilla shape: one timing per subtitle
    /// line, each line id doubling as its locale key.
    /// </summary>
    private void AddTapeData(string itemId, List<TapeSubtitle> subtitles)
    {
        var tapes = _templateTable.Tapes;
        if (tapes == null)
        {
            _logger.Warning("[SPTapes] tape table is null, recorder metadata was not added");
            return;
        }

        if (tapes.Any(t => (string)t.Id == itemId))
        {
            return;
        }

        tapes.Add(new SubtitleGroupData
        {
            Id = itemId,
            Subtitles = subtitles
                .Select(s => new SubtitleTiming
                {
                    Id = s.Key,
                    Start = s.Start,
                    End = s.End
                })
                .ToList()
        });
    }

    /// <summary>
    /// Adds the per-tape subtitle and transcript locale entries to every loaded
    /// language, so the recorder panel and item tooltip always have text.
    /// </summary>
    private void AddTapeLocales(string tapeId, string transcript, List<TapeSubtitle> subtitles)
    {
        var globals = _localeTable.Global;
        if (globals == null || globals.Count == 0)
        {
            _logger.Warning("[SPTapes] locale table is empty, tape text was not added");
            return;
        }

        var subtitlesKey = "TapesSubs/" + tapeId;
        var transcriptKey = "TapesText/" + tapeId;

        foreach (var lazy in globals.Values)
        {
            lazy.AddTransformer(dict =>
            {
                dict[subtitlesKey] = string.Empty;
                dict[transcriptKey] = transcript;

                foreach (var line in subtitles)
                {
                    dict[line.Key] = line.Text;
                }

                return dict;
            });
        }
    }

    /// <summary>
    /// The clone is still a tape template so it keeps the tape locale keys, the
    /// handbook entry and the icon. Its item type is changed to a plain item:
    /// the game builds every tape item as a quest object, and a quest object is
    /// always swept into the task item stash. A plain item has no such rule, so
    /// a tape behaves like any other inventory item. The recorder is given a
    /// stand-in tape by the client plugin when it needs one.
    /// </summary>
    private void MakeOrdinaryItem(string itemId)
    {
        try
        {
            if (!_templateTable.Items.TryGetValue(itemId, out var template) || template == null)
            {
                return;
            }

            template.Type = "Item";
            if (template.Properties != null)
            {
                template.Properties.QuestItem = false;
            }

            AllowTapesInSpecialAndSecureSlots(itemId);
        }
        catch (Exception ex)
        {
            _logger.Warning($"[SPTapes] could not set the item type for {itemId}: {ex.Message}");
        }
    }

    /// <summary>
    /// The pocket special slots and the secure container grid only accept a fixed
    /// list of item templates. A tape is not on either list, so the game answers
    /// "Item is incompatible". The mod tape is added to both lists, which lets the
    /// player carry it like any other small item.
    /// </summary>
    private void AllowTapesInSpecialAndSecureSlots(string itemId)
    {
        try
        {
            var tape = new MongoId(itemId);

            foreach (var pair in _templateTable.Items)
            {
                var template = pair.Value;
                var props = template?.Properties;
                if (props == null)
                {
                    continue;
                }

                // Special slots: the ones that take the recorder take the tape too.
                foreach (var slot in props.Slots ?? Enumerable.Empty<Slot>())
                {
                    foreach (var filter in slot?.Properties?.Filters ?? Enumerable.Empty<SlotFilter>())
                    {
                        if (filter?.Filter != null
                            && filter.Filter.Contains(SPTapesConst.RecorderNodeId))
                        {
                            AddTapeToFilter(filter.Filter, tape);
                        }
                    }
                }

                // Every container: every grid gets the tape, except the containers
                // that are specific to one item type (ammo, food, grenade, medical,
                // wallet, magazine, armor plate). Those keep their own filter.
                if (IsExcludedContainer(template))
                {
                    continue;
                }

                foreach (var grid in props.Grids ?? Enumerable.Empty<Grid>())
                {
                    foreach (var filter in grid?.Properties?.Filters ?? Enumerable.Empty<GridFilter>())
                    {
                        if (filter?.Filter != null)
                        {
                            AddTapeToFilter(filter.Filter, tape);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"[SPTapes] slot list change for {itemId} failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Adds a tape to a filter list only when the list is a real whitelist that
    /// does not already accept every item. An empty filter allows anything, and a
    /// filter holding the root Item node already accepts the tape because the tape
    /// is parented to that node. Appending the tape to either would narrow the
    /// container: SPT's bot loot placement only treats a grid as "any item" while
    /// its filter is exactly the root Item node, so adding a tape there stops bots
    /// from receiving any loot in their pockets, rigs and backpacks.
    /// </summary>
    private static void AddTapeToFilter(HashSet<MongoId> filter, MongoId tape)
    {
        if (filter == null || filter.Count == 0)
        {
            return;
        }

        if (filter.Contains(SPTapesConst.OrdinaryParentId) || filter.Contains(tape))
        {
            return;
        }

        filter.Add(tape);
    }

    /// <summary>The container templates that stay specific to one item type.</summary>
    private static readonly HashSet<string> ExcludedContainerIds = new()
    {
        // Ammo
        "5aafbde786f774389d0cbc0f", // item_container_ammo
        "5909d45286f77465a8136dc6", // lc_crate_ammo
        "67adf4b81c58bd68b2002fec", // lc_crate_ammo_labyrinth
        "6aa31b9cc7786a441c08d085", // lc_furn_gunsafe_ammo_rich
        // Food
        "5c093db286f7740a1b2617e3", // item_container_food
        "6937ecd37713b904480013ac", // item_container_food_hotrod
        "5d6fd13186f77424ad2a8c69", // lc_crate_food
        "6a8d775c1bfd020505051676", // lc_crate_food_lock
        // Grenade
        "5e2af55f86f7746d4159f07c", // item_container_grenade
        "5909d36d86f774660f0bb900", // lc_crate_grenade
        "67adf4eb110ba15da90c6413", // lc_crate_grenade_labyrinth
        // Medical
        "5aafbcd986f7745e590fff23", // item_container_meds
        "6a997c025aec2a3abc08b152", // item_container_meds_candidate
        // Wallet
        "5783c43d2459774bbe137486", // item_container_wallet
        "6937eccbfd921faceb0dfecd", // item_container_wallet_loui
        "60b0f6c058e0b0481a09ad11", // item_container_wallet_wz
        "6ad0ec26a41fb8f9ce0177e8", // lc_bag_wallet_ev_hw
        // Magazine
        "5c127c4486f7745625356c13", // item_container_mag
        // Armor plate
        "67600929bd0a0549d70993f6", // item_container_plates
        // Dogtags
        "5c093e3486f77430cb02e593", // item_container_dogtag
        "6937ecc3dbdccab44605fcf0", // item_container_dogtag_twitch
        // Cardholder
        "619cbf9e0a7c3a1a2731940a", // item_container_keycard
        // Stim / medical kit bag
        "5909d4c186f7746ad34e805a", // lc_bag_medkit
        "619cbf7d23893217ec30b689", // item_container_injector
    };

    /// <summary>True when the container is one of the item-specific types that keep their filter.</summary>
    private bool IsExcludedContainer(TemplateItem template)
    {
        return template != null && ExcludedContainerIds.Contains(template.Id.ToString());
    }

    /// <summary>True when the template is a secure container or a child of one.</summary>
    private bool IsUnderSecureContainer(TemplateItem template)
    {
        var current = template;
        for (var depth = 0; current != null && depth < 20; depth++)
        {
            if ((string)current.Parent == SPTapesConst.SecureContainerBaseId)
            {
                return true;
            }

            current = _templateTable.Items.TryGetValue(current.Parent, out var parent) ? parent : null;
        }

        return false;
    }

    private void AddToAssort(TraderAssort assort, string itemId, double price)
    {
        var rowId = SPTapesConst.AssortKey(itemId);

        if (assort.Items.Any(i => (string)i.Id == rowId))
        {
            return;
        }

        assort.Items.Add(new Item
        {
            Id = rowId,
            Template = itemId,
            ParentId = "hideout",
            SlotId = "hideout",
            Upd = new Upd
            {
                StackObjectsCount = 1,
                UnlimitedCount = true
            }
        });

        assort.BarterScheme[rowId] = new List<List<BarterScheme>>
        {
            new()
            {
                new BarterScheme
                {
                    Count = price,
                    Template = SPTapesConst.RoubleId
                }
            }
        };

        assort.LoyalLevelItems[rowId] = 1;
    }

    private static string ModDirectory
    {
        get
        {
            try
            {
                return IOPath.GetDirectoryName(typeof(SPTapesLoader).Assembly.Location);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Reads the ids of every tape template earlier starts created. An id that
    /// no track file makes in this start is a missing tape.
    /// </summary>
    private void LoadKnownTapeIds()
    {
        var dir = ModDirectory;
        if (dir == null)
        {
            return;
        }

        var path = IOPath.Combine(dir, TapeIdsFile);
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var line in File.ReadAllLines(path))
        {
            var id = line.Trim();
            if (id.Length == 24)
            {
                SPTapesTapeIds.RegisterHistorical(id);
            }
        }
    }

    /// <summary>
    /// Saves every id this start uses, together with older ids that a profile
    /// item or a recorder file still refers to. Other old ids are dropped, so
    /// the file does not grow forever after many renames.
    /// </summary>
    private void SaveKnownTapeIds()
    {
        var dir = ModDirectory;
        if (dir == null)
        {
            return;
        }

        try
        {
            var current = new HashSet<string>(
                SPTapesTapeIds.Snapshot,
                StringComparer.OrdinalIgnoreCase);
            var all = new HashSet<string>(
                SPTapesTapeIds.HistoricalSnapshot,
                StringComparer.OrdinalIgnoreCase);
            all.UnionWith(current);

            var keep = ReadReferencedIds(dir, all, current);
            SPTapesTapeIds.SetHistorical(keep);

            var path = IOPath.Combine(dir, TapeIdsFile);
            var temp = path + ".tmp";
            File.WriteAllLines(temp, keep.OrderBy(id => id, StringComparer.OrdinalIgnoreCase));
            File.Move(temp, path, true);
        }
        catch (Exception ex)
        {
            _logger.Warning($"[SPTapes] tape id list write failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Returns the ids to keep: every current id, plus each old id that a
    /// recorder file or a profile file still names. When the profiles folder
    /// is missing or a file cannot be read, every id is kept.
    /// </summary>
    private HashSet<string> ReadReferencedIds(string dir, HashSet<string> all, HashSet<string> current)
    {
        var pending = new HashSet<string>(
            all.Where(id => !current.Contains(id)),
            StringComparer.OrdinalIgnoreCase);
        if (pending.Count == 0)
        {
            return all;
        }

        var profiles = ProfileDirectory();
        if (profiles == null)
        {
            return all;
        }

        try
        {
            foreach (var file in new[] { "held-tapes.txt", "held-tapes-applied.txt" })
            {
                var path = IOPath.Combine(dir, file);
                if (File.Exists(path))
                {
                    var text = File.ReadAllText(path);
                    pending.RemoveWhere(id => text.Contains(id, StringComparison.OrdinalIgnoreCase));
                }
            }

            foreach (var file in Directory.EnumerateFiles(profiles, "*.json"))
            {
                if (pending.Count == 0)
                {
                    break;
                }

                var text = File.ReadAllText(file);
                pending.RemoveWhere(id => text.Contains(id, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception ex)
        {
            // A read error must not drop ids we could not check.
            _logger.Warning($"[SPTapes] tape id cleanup skipped: {ex.Message}");
            return all;
        }

        all.ExceptWith(pending);
        return all;
    }

    private static string GameRoot
    {
        get
        {
            var modDir = IOPath.GetDirectoryName(typeof(SPTapesLoader).Assembly.Location);
            return IOPath.GetFullPath(IOPath.Combine(modDir, "..", "..", "..", ".."));
        }
    }

    private static string ProfileDirectory()
    {
        try
        {
            var profiles = IOPath.Combine(GameRoot, "SPT_Runtime", "user", "profiles");
            return Directory.Exists(profiles) ? profiles : null;
        }
        catch
        {
            return null;
        }
    }

    private SPTapesConfig LoadConfig()
    {
        // ...\SPT_Runtime\user\mods\SPTapes
        var modDir = IOPath.GetDirectoryName(typeof(SPTapesLoader).Assembly.Location);
        var gameRoot = GameRoot;
        var configPath = IOPath.Combine(modDir, "config.json");

        var defaults = new SPTapesConfig
        {
            TracksPath = IOPath.Combine(gameRoot, "BepInEx", "plugins", "SPTapes", "tracks")
        };

        try
        {
            if (File.Exists(configPath))
            {
                var cfg = JsonSerializer.Deserialize<SPTapesConfig>(
                    File.ReadAllText(configPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                if (cfg != null)
                {
                    if (string.IsNullOrWhiteSpace(cfg.TracksPath))
                    {
                        cfg.TracksPath = defaults.TracksPath;
                    }
                    else if (!IOPath.IsPathRooted(cfg.TracksPath))
                    {
                        cfg.TracksPath = IOPath.GetFullPath(IOPath.Combine(gameRoot, cfg.TracksPath));
                    }

                    return cfg;
                }
            }
            else
            {
                File.WriteAllText(configPath, JsonSerializer.Serialize(defaults, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"[SPTapes] config read failed, using defaults: {ex.Message}");
        }

        return defaults;
    }

    private static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max ? value : value.Substring(0, max);
}
