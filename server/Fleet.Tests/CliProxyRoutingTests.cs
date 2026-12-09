using Fleet.Core.Coordination;
using Fleet.Server.CliProxy;

namespace Fleet.Tests;

/// <summary>Which clients a CLIProxy model catalog routes to, for Agents that know only some of the registered AI clients.</summary>
public sealed class CliProxyRoutingTests
{
    private static readonly string[] BothModes = [AiClientRegistry.NativeMode, AiClientRegistry.CliProxyMode];

    // A fifth CLIProxy client behind a capability that an Agent announcing only antigravity lacks (ClaudeSkills stands in for a new one).
    private static readonly AiClientDescriptor Fifth =
        new("fifth", "Fifth", ".fifth", "AGENTS.md", AgentCapabilities.ClaudeSkills, null, BothModes, ["gpt"]);

    private static readonly IReadOnlyList<AiClientDescriptor> WithFifth = [.. AiClientRegistry.All, Fifth];

    private static Dictionary<string, string[]> Defaults(bool withFifth) => new(StringComparer.Ordinal)
    {
        ["claude"] = ["claude"],
        ["gpt"] = withFifth ? ["codex", "opencode", "fifth"] : ["codex", "opencode"],
        ["gemini"] = ["antigravity"],
        ["other"] = ["opencode"],
    };

    [Fact]
    public void An_agent_is_never_routed_to_a_client_whose_capability_it_did_not_announce()
    {
        var routing = Defaults(withFifth: true);
        routing["claude"] = ["claude", "codex", "opencode", "antigravity", "fifth"];

        var result = CliProxySelectionStore.ClientRoutingFor(routing, Defaults(withFifth: true), AgentCapabilities.Antigravity, WithFifth);

        Assert.DoesNotContain("fifth", result.Values.SelectMany(clients => clients));
        Assert.Equal(["claude", "codex", "opencode", "antigravity"], result["claude"]);
        Assert.Equal(["codex", "opencode"], result["gpt"]);
        Assert.Equal(["antigravity"], result["gemini"]);
    }

    [Fact]
    public void An_agent_that_announced_every_client_gets_the_routing_unchanged()
    {
        var routing = Defaults(withFifth: true);
        var result = CliProxySelectionStore.ClientRoutingFor(routing, Defaults(withFifth: true),
            AgentCapabilities.Antigravity | AgentCapabilities.ClaudeSkills, WithFifth);
        Assert.Same(routing, result);
    }

    [Fact]
    public void An_agent_without_antigravity_keeps_the_three_key_catalog()
    {
        var routing = Defaults(withFifth: false);
        routing["claude"] = ["claude", "antigravity"];
        routing["gemini"] = ["antigravity"];

        var result = CliProxySelectionStore.ClientRoutingFor(routing, Defaults(withFifth: false), AgentCapabilities.None, AiClientRegistry.All);

        Assert.Equal(["claude", "gpt", "other"], result.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["claude"], result["claude"]);
        Assert.DoesNotContain("antigravity", result.Values.SelectMany(clients => clients));
    }
}
