using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Core.Coordination;
using Fleet.Server.Transport;

namespace Fleet.Tests;

/// <summary>
/// <see cref="AiClientRegistry"/> is committed as <c>contracts/operator/ai-clients.json</c>. The Agent's adapter table and the
/// dashboard's client module are checked against that file, so a client added to one registry and not the others fails a test.
/// </summary>
public sealed class AiClientRegistryTests
{
    /// <summary>Set to <c>1</c> to write the registry to the committed file instead of comparing.</summary>
    public const string UpdateVariable = "FLEET_UPDATE_AI_CLIENTS";

    [Fact]
    public async Task Registry_matches_the_committed_contract()
    {
        var path = Path.Combine(RepositoryRoot(), "contracts", "operator", "ai-clients.json");
        var text = Contract().ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            await File.WriteAllTextAsync(path, text);
            return;
        }
        var committed = File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
        Assert.True(committed.ReplaceLineEndings("\n") == text, $"""
            AiClientRegistry no longer matches contracts/operator/ai-clients.json.
            If you added or changed an AI client, regenerate the file, then update the Agent's adapter table
            (clients/bins/fleet-agent/src/ai_client/adapters.rs) and the dashboard's dashboard/src/api/aiClients.ts:
              {UpdateVariable}=1 dotnet test Fleet.slnx --filter FullyQualifiedName~AiClientRegistryTests
            """);
    }

    [Fact]
    public void Every_client_after_the_first_three_needs_a_capability()
    {
        // An Agent rejects a model catalog that routes to a client it does not know, and the Server routes every client without a
        // capability to every Agent. Agents released before a new client must not be routed to it, so the client needs a capability.
        Assert.Equal(["codex", "opencode", "claude"],
            AiClientRegistry.All.Where(client => client.Capability == AgentCapabilities.None).Select(client => client.Id));
    }

    [Fact]
    public void Ids_are_unique_and_safe_in_a_target_name()
    {
        Assert.Equal(AiClientRegistry.All.Count, AiClientRegistry.All.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(AiClientRegistry.All, client =>
        {
            Assert.Matches("^[a-z][a-z0-9-]*$", client.Id);
            Assert.NotEmpty(client.Modes);
            Assert.All(client.Modes, mode => Assert.Contains(mode, new[] { AiClientRegistry.NativeMode, AiClientRegistry.CliProxyMode }));
            Assert.All(client.DefaultRoutes, route => Assert.Contains(route, new[] { "claude", "gpt", "gemini", "other" }));
        });
    }

    [Fact]
    public void Capability_targets_are_the_ones_older_agents_must_not_be_served()
    {
        Assert.Equal(
            [("skills/claude", AgentCapabilities.ClaudeSkills), ("skills/antigravity", AgentCapabilities.Antigravity),
                ("ai-client/antigravity", AgentCapabilities.Antigravity), ("agent-file/antigravity", AgentCapabilities.Antigravity)],
            AiClientRegistry.CapabilityTargets);
    }

    private static JsonObject Contract() => new()
    {
        ["clients"] = new JsonArray(AiClientRegistry.All.Select(client => (JsonNode)new JsonObject
        {
            ["id"] = client.Id,
            ["displayName"] = client.DisplayName,
            ["configPath"] = client.ConfigPath,
            ["agentFile"] = client.AgentFileName,
            ["capability"] = Token(client.Capability),
            ["skills"] = client.Skills is null ? null : new JsonObject
            {
                ["path"] = client.Skills.Path,
                ["capability"] = Token(client.Skills.Capability),
            },
            ["modes"] = new JsonArray(client.Modes.Select(x => (JsonNode)x).ToArray()),
            ["defaultRoutes"] = new JsonArray(client.DefaultRoutes.Select(x => (JsonNode)x).ToArray()),
        }).ToArray()),
    };

    // The X-Fleet-Agent-Capabilities token the Agent announces for a capability.
    private static string? Token(AgentCapabilities capability) => capability switch
    {
        AgentCapabilities.None => null,
        AgentCapabilities.ClaudeSkills => FleetEndpoints.ClaudeSkillsCapability,
        AgentCapabilities.Antigravity => FleetEndpoints.AntigravityCapability,
        _ => throw new InvalidOperationException($"Map {capability} to its X-Fleet-Agent-Capabilities token here and in FleetEndpoints.")
    };

    private static string RepositoryRoot([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));
}
