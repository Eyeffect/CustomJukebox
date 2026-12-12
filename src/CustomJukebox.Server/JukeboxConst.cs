using System;
using System.Security.Cryptography;
using System.Text;

namespace CustomJukebox.Server;

/// <summary>
/// Constants and the deterministic id scheme shared with the client plugin.
/// Both sides must derive identical ids from the same file name, otherwise a
/// tape bought from Ragman will not resolve to its audio file in raid.
/// </summary>
public static class JukeboxConst
{
    /// <summary>
    /// Vanilla "audio tape - start of the mission (BEAR)". Unlike most tapes this
    /// one has no QuestConditions, so the clone starts out as a plain playable
    /// tape instead of a quest item.
    /// </summary>
    public const string TapeTemplateId = "68889a2f94cca0a80b070af1";

    /// <summary>Vanilla "Tapes" node, parent of every tape item.</summary>
    public const string TapesParentId = "6516b0f21e733a595c1016fb";

    /// <summary>
    /// Root "Item" node. A mod tape hangs under this node instead of the tape
    /// node, so no rule for tapes applies to it: the server does not send it to
    /// the task item stash, and the client builds a plain item for it.
    /// </summary>
    public const string OrdinaryParentId = "54009119af1c881c07000029";

    /// <summary>
    /// Root handbook category that holds all 18 vanilla tapes. The recorder's
    /// "Play tape" window lists tapes out of the handbook, so a tape that is not
    /// in this category is invisible there even when the player owns it.
    /// </summary>
    public const string TapeHandbookCategoryId = "65bcab6877b93a04772ae2d8";

    /// <summary>Vanilla "Recorder" node. The pocket special slots accept it.</summary>
    public const string RecorderNodeId = "650afb5c1b1a473fcb3a7d55";

    /// <summary>Vanilla "MobContainer" node, parent of every secure container.</summary>
    public const string SecureContainerBaseId = "5448bf274bdc2dfc2f8b456a";

    /// <summary>Ragman.</summary>
    public const string RagmanId = "5ac3b934156ae10c4430e83c";

    /// <summary>Roubles.</summary>
    public const string RoubleId = "5449016a4bdc2d6f028b456f";

    /// <summary>Prefix identifying a mod tape in TapeID lookups.</summary>
    public const string TapeIdPrefix = "jbx_";

    /// <summary>
    /// Deterministic 24 hex id for one subtitle line of a tape. The client uses
    /// it as the locale key of the line text.
    /// </summary>
    public static string SubtitleKey(string tapeId, int index)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes($"customjukebox-sub|{tapeId}|{index}"));
        return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 24);
    }

    /// <summary>24 hex chars, stable across restarts and identical on the client.</summary>
    public static string TrackKey(string fileName)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("customjukebox|" + fileName.ToLowerInvariant()));
        return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 24);
    }

    /// <summary>Distinct 24 hex id for the assort row (must not equal the item tpl).</summary>
    public static string AssortKey(string itemId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("customjukebox-assort|" + itemId));
        return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 24);
    }

    public static string TapeIdFor(string fileName) => TapeIdPrefix + TrackKey(fileName);
}
