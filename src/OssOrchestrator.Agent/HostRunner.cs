using System.Diagnostics;

namespace OssOrchestrator.Agent;

/// <summary>
/// Where a managed local session runs: this machine, or a POSIX host reached over SSH (an alias from the
/// agent user's ~/.ssh/config, so keys and jump hosts come from there). The repo folder and the worktree
/// paths mean different things on the two: locally they are this machine's paths, remotely the host's.
/// Paths are never normalized across machines — a remote path is stored and used exactly as written.
/// </summary>
public sealed class HostTarget(string? host, string repoFolder)
{
    public string? Host { get; } = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
    /// <summary>The clone of the repo the session works in: this machine's folder locally, the host's folder remotely.</summary>
    public string RepoFolder { get; } = repoFolder;
    public bool IsRemote => Host is not null;

    /// <summary>The ssh executable. ORC_SSH_PATH overrides the ssh on the PATH.</summary>
    public static string SshPath => Environment.GetEnvironmentVariable("ORC_SSH_PATH") ?? "ssh";

    public static HostTarget FromProfile(AgentProfileDoc profile, string localFolder) =>
        new(profile.Host, string.IsNullOrWhiteSpace(profile.Host) ? localFolder : profile.RepoFolder ?? "");

    /// <summary>The target a stored session belongs to. The session record snapshots host and folder at launch,
    /// so cleanup and resume keep working after the profile is edited or deleted.</summary>
    public static HostTarget FromDoc(CloudDoc doc, string localFolder) =>
        new(doc.Host, string.IsNullOrWhiteSpace(doc.Host) ? localFolder : doc.RepoFolder ?? localFolder);

    /// <summary>How a path on this target is shown in logs: as written locally, host:path remotely.</summary>
    public string Describe(string path) => IsRemote ? $"{Host}:{path}" : path;

    /// <summary>Joins a file name onto a folder on this target, with this target's separators. Pure.</summary>
    public string JoinPath(string folder, string name) =>
        IsRemote
            ? folder.TrimEnd('/') + "/" + name
            : Path.Combine(RepoPaths.Normalize(folder), name);

    /// <summary>Single-quotes a value for a POSIX shell, so paths and arguments survive spaces and quotes. Pure.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>The ssh arguments for running one command on the host without a terminal. Pure.</summary>
    public static IReadOnlyList<string> SshArgs(string host, string remoteCommand) =>
        ["-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=15", host, remoteCommand];

    /// <summary>Runs a program with arguments on this target, in a folder on it. Locally a plain process;
    /// remotely the same over ssh, with the folder as the remote working directory.</summary>
    public async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(string? cwd, string program, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!IsRemote)
        {
            var psi = new ProcessStartInfo(program)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = cwd ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{program} did not start");
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return (p.ExitCode, await stdout, await stderr);
        }

        var remote = (cwd is null ? "" : $"cd {Quote(cwd)} && ") + Quote(program) + string.Concat(args.Select(a => " " + Quote(a)));
        var sshPsi = new ProcessStartInfo(SshPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var a in SshArgs(Host!, remote)) sshPsi.ArgumentList.Add(a);
        using var proc = Process.Start(sshPsi) ?? throw new InvalidOperationException("ssh did not start");
        var sshOut = proc.StandardOutput.ReadToEndAsync(ct);
        var sshErr = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return (proc.ExitCode, await sshOut, await sshErr);
    }

    /// <summary>Whether a folder exists on this target. Reachable is false when the host could not be contacted
    /// at all (ssh exit 255), which callers treat as "try again next pass" rather than "gone".</summary>
    public async Task<(bool Exists, bool Reachable)> ExistsAsync(string path, CancellationToken ct)
    {
        if (!IsRemote) return (Directory.Exists(RepoPaths.Normalize(path)), true);
        var (exit, _, _) = await RunAsync(null, "test", ["-d", path], ct);
        return exit == 0 ? (true, true) : exit == 255 ? (false, false) : (false, true);
    }

    /// <summary>Checks, before anything is claimed, that a remote host can run the session: fx on its PATH
    /// (the installer puts it in ~/.local/bin, which a plain ssh shell does not have), the worktree folder
    /// present, and the repo folder a git clone. A local target always passes, as the old paths did.</summary>
    public Task<(bool Ok, string Error)> PreflightAsync(string pwd, CancellationToken ct) => PreflightAsync(pwd, "fx", ct);

    /// <summary>Like <see cref="PreflightAsync(string, CancellationToken)"/> for the chosen ACP agent: fx is
    /// installed in ~/.local/bin and opencode in ~/.opencode/bin, neither on a plain ssh shell's PATH.</summary>
    public async Task<(bool Ok, string Error)> PreflightAsync(string pwd, string program, CancellationToken ct)
    {
        if (!IsRemote) return (true, "");
        var script = $"export PATH=\"$HOME/.opencode/bin:$HOME/.local/bin:$PATH\"; command -v {program} >/dev/null && test -d {Quote(pwd)} && cd {Quote(RepoFolder)} && git rev-parse --git-dir >/dev/null";
        var (exit, _, stderr) = await RunAsync(null, "bash", ["-lc", script], ct);
        if (exit == 0) return (true, "");
        var detail = stderr.Trim();
        return (false, exit == 255
            ? $"host {Host} is unreachable (is it awake and is the ssh alias set up?)"
            : $"the host {Host} cannot run a session yet ({program} on PATH, working folder {pwd}, repo folder {RepoFolder})" + (detail.Length == 0 ? "" : $": {detail}"));
    }
}
