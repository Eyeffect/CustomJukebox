using System.Collections.Generic;

using SPTarkov.Server.Core.Models.Spt.Mod;

namespace CustomJukebox.Server;

/// <summary>
/// SPT 5.x discovers mods through a class implementing IModMetadata.
/// No package.json is used anymore.
/// </summary>
public class JukeboxMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.eye.customjukebox";
    public string Name { get; init; } = "SPTapes";
    public string Author { get; init; } = "Eyeffect";
    public List<string> Contributors { get; init; } = new();
    public SemanticVersioning.Version Version { get; init; } = new(1, 4, 0);
    public SemanticVersioning.Range SptVersion { get; init; } = new(">=4.0.0");
    public bool HasPrepatcher { get; init; }
    public List<string> Incompatibilities { get; init; } = new();
    public Dictionary<string, SemanticVersioning.Range> ModDependencies { get; init; } = new();
    public string Url { get; init; } = "https://github.com/Eyeffect/SPTapes";
    public string License { get; init; } = "MIT";
}
