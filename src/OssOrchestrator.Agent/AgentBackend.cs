namespace OssOrchestrator.Agent;

/// <summary>Which ACP agent a local agent profile runs: fx (default) or opencode. Pure.</summary>
public static class AgentBackend
{
    /// <summary>The model an opencode profile uses when its model is blank.</summary>
    public const string OpenCodeDefaultModel = AgentProfileDoc.OpenCodeDefaultModel;

    public static bool IsOpenCode(AgentProfileDoc profile) =>
        string.Equals(profile.Agent?.Trim(), "opencode", StringComparison.OrdinalIgnoreCase);

    public static string Name(AgentProfileDoc profile) => IsOpenCode(profile) ? "opencode" : "fx";

    /// <summary>The model value opencode's model config option takes: provider/model, defaulting to its DeepSeek free model.</summary>
    public static string OpenCodeModel(AgentProfileDoc profile) =>
        string.IsNullOrWhiteSpace(profile.Model) ? OpenCodeDefaultModel : profile.Model.Trim();

    /// <summary>The launch arguments of the profile's ACP process. fx takes its flags at launch; opencode is configured over ACP.</summary>
    public static IReadOnlyList<string> Args(AgentProfileDoc profile) =>
        IsOpenCode(profile)
            ? ["acp"]
            : AcpClient.ArgsFor(profile.Model, profile.Provider, profile.Effort, profile.PermissionMode);
}
