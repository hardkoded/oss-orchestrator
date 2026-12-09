namespace OssOrchestrator.Agent;

/// <summary>
/// Folder paths as this machine knows them. The config was seeded on Windows, where the repos live under
/// C:\Source\…, so a Windows-style folder here is mapped to the same repo under ~/Code on this machine.
/// </summary>
public static class RepoPaths
{
    /// <summary>
    /// The usable form of a stored folder path: separators as this OS uses them, and a Windows
    /// "&lt;drive&gt;:\Source\…" root rewritten to "~/Code/…" when that folder exists here.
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
        return OperatingSystem.IsWindows() ? slashes.Replace('/', '\\') : slashes;
    }
}
