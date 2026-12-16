using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Core.Coordination;
using Fleet.Server.Source;
using Fleet.Server.Transport;

namespace Fleet.Tests;

public sealed class WireContractTests
{
    [Fact]
    public void Source_rescan_results_write_the_fields_the_untyped_answers_wrote()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        WireJson.Configure(options);
        var diagnostics = new[] { new SourceDiagnostic("unknown_node", "Node alias 'x' is not enrolled.", "fleet.yml") };
        var publication = new PublicationResult(PublicationOutcome.Unchanged, "abc", new(Guid.Parse("00000000-0000-0000-0000-000000000001")), null, 0);
        (SourceRescanResult Typed, object Untyped)[] cases =
        [
            (new SourceRescanResult.Status("disabled"), new { outcome = "disabled" }),
            (new SourceRescanResult.Unchanged("unchanged", "abc"), new { outcome = "unchanged", sourceRevision = "abc" }),
            (new SourceRescanResult.Invalid("invalid", null, diagnostics), new { outcome = "invalid", sourceRevision = (string?)null, diagnostics }),
            (new SourceRescanResult.Published(publication), publication),
        ];
        // POST source/rescan serializes the runtime type, as it did for the anonymous objects and PublicationResult it returned before.
        foreach (var (typed, untyped) in cases)
            Assert.Equal(JsonSerializer.Serialize(untyped, untyped.GetType(), options), JsonSerializer.Serialize(typed, typed.GetType(), options));
    }

    [Fact]
    public void Node_page_matches_the_fixture_read_by_the_Rust_CLI()
    {
        var page = new Page<NodeStatus>([new(new(Guid.Parse("00000000-0000-0000-0000-000000000001")),
            "studio-mini", false, new DateTimeOffset(2026, 10, 25, 14, 29, 10, TimeSpan.Zero), FreshnessState.Fresh, "macos",
            new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero), null, new DateTimeOffset(2026, 10, 30, 9, 0, 0, TimeSpan.Zero),
            new(0, 0, 4, 1, 0), "a3f9c21d0c5b4e8f9a1b2c3d4e5f60718293a4b5",
            new("home", 92.3, 871203905536, 72818462720, 994662584320, new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.Zero)),
            new("0.8.0", "0.8.1", true, new("Fedora Linux", "44"), "x86_64", "studio-mini.home.arpa", true), FailedUpdate)], null);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        WireJson.Configure(options);
        var actual = JsonSerializer.SerializeToNode(page, options);
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "contracts/operator/nodes-page.json")));
        Assert.True(JsonNode.DeepEquals(expected, actual));
    }

    [Fact]
    public void Node_detail_agent_matches_the_fixture_read_by_the_Rust_CLI()
    {
        var agent = new NodeAgent("0.8.0", "0.8.1", true, new("Fedora Linux", "44", "7.2.11-200.fc44.x86_64"), "x86_64",
            "studio-mini.home.arpa", "joan", "homebrew", "systemd", "~/.local/state/fleet-agent",
            new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.Zero), true);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        WireJson.Configure(options);
        var actual = JsonSerializer.SerializeToNode(agent, options);
        var detail = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "contracts/operator/node-detail.json")))!;
        Assert.True(JsonNode.DeepEquals(detail["agent"], actual));
        Assert.True(JsonNode.DeepEquals(detail["agentUpdate"], JsonSerializer.SerializeToNode(FailedUpdate, options)));
    }

    // The update the fixtures show: a failed update from 0.8.0 to 0.8.1.
    private static readonly AgentUpdateStatus FailedUpdate = new("0.8.0", "0.8.1", "failed", "agent_update_crash_loop", "operator",
        new DateTimeOffset(2026, 10, 25, 13, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 25, 13, 6, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 10, 25, 13, 6, 0, TimeSpan.Zero));

    [Fact]
    public void Enrollment_delivery_fixture_uses_the_shared_response_contract()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "contracts/operator/enrollment-token-response.json"));
        var value = JsonSerializer.Deserialize<EnrollmentAuthorization>(text, JsonSerializerOptions.Web);
        Assert.NotNull(value);
        Assert.Equal("enrollment-token-fixture", value.Token);
        Assert.Equal(new DateTimeOffset(2026, 9, 7, 0, 15, 0, TimeSpan.Zero), value.ExpiresAt);
    }

    // Response bodies that were anonymous objects are named records now, so the OpenAPI document describes them. The JSON must not change.
    [Fact]
    public void Named_response_records_write_the_JSON_of_the_anonymous_objects_they_replace()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        WireJson.Configure(options);
        string Json(object value) => JsonSerializer.Serialize(value, value.GetType(), options);
        var at = new DateTimeOffset(2026, 10, 25, 14, 29, 10, TimeSpan.Zero);
        var id = Guid.Parse("00000000-0000-0000-0000-000000000001");

        Assert.Equal(Json(new { revoked = true }), Json(new RevokeResult(true)));
        Assert.Equal(Json(new { removed = true }), Json(new RemoveResult(true)));
        Assert.Equal(Json(new { id, ExpiresAt = at, link = "https://fleet/enroll#x" }), Json(new EnrollmentLinkCreated(id, at, "https://fleet/enroll#x")));
        var results = new List<AgentUpdateResult> { new("studio-mini", id, true, null, null, FailedUpdate), new("gone", null, false, "node_not_found", "Node was not found.", null) };
        Assert.Equal(Json(new { targetVersion = "0.8.1", items = results }), Json(new AgentUpdatesResponse("0.8.1", results)));
        IReadOnlyList<ErrorCatalogEntry> entries = [new("boom", "agent", "Boom", "It broke.", ["Fix it."])];
        Assert.Equal(Json(new { items = entries }), Json(new ItemList<ErrorCatalogEntry>(entries)));

        var policy = new Fleet.Server.CliProxy.CliProxySelectionPolicy(true, ["gpt-6"], new() { ["gpt-6-pro"] = true }, ["claude"]);
        var models = new[] { new Fleet.Server.CliProxy.CliProxySelectionModel("gpt-6-pro", ["high"], "gpt-6", "GPT 6", true) };
        var catalog = new Fleet.Server.CliProxy.CliProxySelectionCatalog("https://proxy/v1", models, policy, 3);
        var anonymous = new { baseUrl = "https://proxy/v1", models, policy, version = 3L };
        Assert.Equal(Json(new { catalogs = new[] { anonymous } }), Json(new Fleet.Server.CliProxy.CliProxySelectionList([catalog])));
        Assert.Equal(Json(new { catalog = anonymous }), Json(new Fleet.Server.CliProxy.CliProxySelectionSaved(catalog)));
    }

    [Fact]
    public void Skill_assignments_omit_the_managed_file_extension()
    {
        var assignment = new AgentAssignment(
            new(Guid.NewGuid()), new(Guid.NewGuid()), new(Guid.NewGuid()), new(Guid.NewGuid()),
            "skills", new("home", ".agents/skills"), []);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        WireJson.Configure(options);

        var json = JsonSerializer.SerializeToNode(assignment, options)!.AsObject();

        Assert.False(json.ContainsKey("file"));
        Assert.False(json.ContainsKey("aiClient"));
    }

    [Fact]
    public void AI_client_assignments_use_a_typed_extension_without_a_credential()
    {
        var assignment = new AgentAssignment(
            new(Guid.NewGuid()), new(Guid.NewGuid()), new(Guid.NewGuid()), new(Guid.NewGuid()),
            "ai-client/codex", new("home", ".codex"), [], AiClient: new(
                "fleet.ai-client/v1", "codex", "cliproxy", "https://proxy.example/v1", "gpt-6-astra"));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        WireJson.Configure(options);

        var json = JsonSerializer.SerializeToNode(assignment, options)!.AsObject();
        var aiClient = json["aiClient"]!.AsObject();

        Assert.Equal("cliproxy", aiClient["mode"]!.GetValue<string>());
        Assert.Equal("https://proxy.example/v1", aiClient["baseUrl"]!.GetValue<string>());
        Assert.False(json.ToJsonString().Contains("apiKey", StringComparison.OrdinalIgnoreCase));
    }
}
