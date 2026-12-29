namespace OssOrchestrator.Agent;

/// <summary>
/// Folder paths as this machine knows them. The config was seeded on Windows, where the repos live under
/// C:\Source\…, so a Windows-style folder here is mapped to the same repo under ~/Code on this machine. A
/// folder under another user's code folder (/Users/&lt;name&gt;/Code on a Mac, /home/&lt;name&gt;/Code on Linux or WSL) is
/// mapped the same way, so the agent can move between machines.
/// </summary>
public static class RepoPaths
{
    /// <summary>
    /// The usable form of a stored folder path: separators as this OS uses them, and a Windows
    /// "&lt;drive&gt;:\Source\…" root, or another user's "/Users/&lt;name&gt;/Code" or "/home/&lt;name&gt;/Code" root, rewritten to
    /// "~/Code/…" when that folder exists here.
    /// </summary>
    public static string Normalize(string path, string? home = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        var slashes = path.Replace('\\', '/');
        if (slashes.Length > 3 && char.IsAsciiLetter(slashes[0]) && slashes[1] == ':' && slashes[2] == '/')
        {
            var rest = slashes[3..];
            var cut = rest.IndexOf('/');
            var first = cut < 0 ? rest : rest[..cut];
            var tail = cut < 0 ? "" : rest[(cut + 1)..];
            if (first.Equals("Source", StringComparison.OrdinalIgnoreCase))
            {
                var root = Path.Combine(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Code");
                if (Directory.Exists(root)) return tail.Length == 0 ? root : Path.Combine(root, tail.Replace('/', Path.DirectorySeparatorChar));
            }
        }
        if (OtherUsersCode(slashes, home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) is { } mapped) return mapped;
        return OperatingSystem.IsWindows() ? slashes.Replace('/', '\\') : slashes;
    }

    /// <summary>
    /// The same folder under this user's ~/Code when the path is under another user's code folder (/Users/&lt;name&gt;/Code or
    /// /home/&lt;name&gt;/Code), that folder is not here, and ~/Code exists here, or null. A path under this user's own home is left as it is.
    /// </summary>
    private static string? OtherUsersCode(string slashes, string home)
    {
        if (OperatingSystem.IsWindows()) return null;
        var parts = slashes.Split('/');
        // "", "Users"|"home", name, "Code", ...tail
        if (parts.Length < 4 || parts[0].Length != 0 || parts[2].Length == 0 || parts[3] != "Code" || (parts[1] != "Users" && parts[1] != "home")) return null;
        // A folder that exists here is already right, whoever's code folder it is under.
        if (Directory.Exists(slashes)) return null;
        var ownCode = Path.Combine(home, "Code");
        if (slashes == ownCode || slashes.StartsWith(ownCode + "/", StringComparison.Ordinal)) return null;
        if (!Directory.Exists(ownCode)) return null;
        return parts.Length == 4 ? ownCode : Path.Combine([ownCode, .. parts[4..]]);
    }
}
