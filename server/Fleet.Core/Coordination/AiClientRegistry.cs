namespace Fleet.Core.Coordination;

/// <summary>A separate Skills Target for an AI client that does not read the shared one: <c>skills/{id}</c> at <paramref name="Path"/>.</summary>
public sealed record AiClientSkills(string Path, AgentCapabilities Capability);

/// <summary>
/// One AI client Fleet configures. <paramref name="Id"/> is the client's key in fleet.yml (<c>ai-clients</c> and an agent
/// Target's <c>clients</c>) and in Target names. <paramref name="ConfigPath"/>, below home, holds both its agent file and its
/// connection settings. An Agent is served the client's Targets only once it announces <paramref name="Capability"/>.
/// <paramref name="Modes"/> are the connection modes fleet.yml may select. <paramref name="DefaultRoutes"/> are the CLIProxy
/// model routes the client receives when a proxy's selection sets none.
/// </summary>
public sealed record AiClientDescriptor(
    string Id,
    string DisplayName,
    string ConfigPath,
    string AgentFileName,
    AgentCapabilities Capability,
    AiClientSkills? Skills,
    IReadOnlyList<string> Modes,
    IReadOnlyList<string> DefaultRoutes)
{
    public string TargetName => "ai-client/" + Id;
    public string AgentFileTargetName => "agent-file/" + Id;
    public string? SkillsTargetName => Skills is null ? null : "skills/" + Id;

    /// <summary>Whether the client can use a CLIProxy connection, and so take part in model selection and routing.</summary>
    public bool SupportsCliProxy => Modes.Contains(AiClientRegistry.CliProxyMode);
}

/// <summary>
/// The AI clients Fleet can configure: a closed, static list. Adding a client means one row here, one Agent adapter and the
/// dashboard's row; <c>contracts/operator/ai-clients.json</c> is written from this list and the Agent and dashboard tests compare
/// their own lists with it. The order is the one fleet.yml validation and publication walk when a Target names no clients.
/// </summary>
public static class AiClientRegistry
{
    public const string NativeMode = "native";
    public const string CliProxyMode = "cliproxy";
    private static readonly string[] BothModes = [NativeMode, CliProxyMode];

    public static readonly IReadOnlyList<AiClientDescriptor> All =
    [
        new("codex", "Codex", ".codex", "AGENTS.md", AgentCapabilities.None, null, BothModes, ["gpt"]),
        new("opencode", "OpenCode", ".config/opencode", "AGENTS.md", AgentCapabilities.None, null, BothModes, ["gpt", "other"]),
        new("claude", "Claude Code", ".claude", "CLAUDE.md", AgentCapabilities.None,
            new(".claude/skills", AgentCapabilities.ClaudeSkills), BothModes, ["claude"]),
        // Antigravity reads personal Skills from ~/.gemini/config/skills, not ~/.agents/skills.
        new("antigravity", "Antigravity", ".gemini", "GEMINI.md", AgentCapabilities.Antigravity,
            new(".gemini/config/skills", AgentCapabilities.Antigravity), BothModes, ["gemini"]),
    ];

    private static readonly Dictionary<string, AiClientDescriptor> ById = All.ToDictionary(x => x.Id, StringComparer.Ordinal);

    /// <summary>The client with this id (case-sensitive), or null.</summary>
    public static AiClientDescriptor? Find(string? id) => id is not null && ById.TryGetValue(id, out var client) ? client : null;

    public static AiClientDescriptor Get(string id) => ById[id];

    /// <summary>
    /// Every per-client Target name that needs an Agent capability, with that capability. The rest need none.
    /// </summary>
    public static readonly IReadOnlyList<(string TargetName, AgentCapabilities Capability)> CapabilityTargets =
        All.SelectMany(client => new (string? TargetName, AgentCapabilities Capability)[]
            {
                (client.SkillsTargetName, client.Skills?.Capability ?? AgentCapabilities.None),
                (client.TargetName, client.Capability),
                (client.AgentFileTargetName, client.Capability),
            })
            .Where(x => x.TargetName is not null && x.Capability != AgentCapabilities.None)
            .Select(x => (x.TargetName!, x.Capability))
            .ToArray();
}
