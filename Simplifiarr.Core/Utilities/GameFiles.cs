namespace Simplifiarr.Core.Utilities;

/// <summary>
/// Game files: disc images and cartridge ROMs. A media server can list a
/// PlayStation disc's .bin/.cue as a film, but it isn't one, so film and
/// show lookups leave them out.
/// </summary>
public static class GameFiles
{
    // .iso is left out on purpose: it's often a film's DVD or Blu-ray.
    private static readonly HashSet<string> Extensions =
        new([".bin", ".cue", ".chd", ".cso", ".pbp", ".gdi", ".cdi", ".ecm", ".rvz", ".wbfs", ".wua", ".nsp", ".xci", ".3ds", ".cia", ".nds",
             ".gba", ".gb", ".gbc", ".nes", ".sfc", ".smc", ".md", ".gen", ".32x", ".z64", ".n64", ".v64", ".sms", ".gg", ".pce", ".a26", ".lnx"],
            StringComparer.OrdinalIgnoreCase);

    /// <summary>True for a game file, or anything inside a "roms" folder.</summary>
    public static bool IsGame(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (Extensions.Contains(Path.GetExtension(path)) ||
         path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
             .Any(part => part.Equals("roms", StringComparison.OrdinalIgnoreCase)));
}
