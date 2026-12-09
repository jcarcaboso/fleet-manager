using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Core.Coordination;
using Fleet.Server.CliProxy;
using Fleet.Server.Transport;

namespace Fleet.Tests;

/// <summary>
/// The Agent protocol fixtures in <c>contracts/agent/</c>, which the Rust Agent's tests read too. Request fixtures must bind through
/// the Server's request types and serialize back unchanged; response fixtures must equal what the Server's response models serialize
/// to. A renamed, removed or added field on either side fails one of the two test suites.
/// </summary>
public sealed class AgentWireContractTests
{
    private static readonly Guid Workspace = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly NodeId Node = new(Guid.Parse("00000000-0000-0000-0000-00000000000b"));
    private const string Certificate = "-----BEGIN CERTIFICATE-----\nZmxlZXQtY29udHJhY3QtZml4dHVyZS1jZXJ0aWZpY2F0ZQ==\n-----END CERTIFICATE-----\n";
    private const AgentCapabilities AllCapabilities =
        AgentCapabilities.DiskUsage | AgentCapabilities.AgentUpdate | AgentCapabilities.ClaudeSkills | AgentCapabilities.Antigravity;

    public static TheoryData<string, Type> Requests => new()
    {
        { "enroll-request.json", typeof(EnrollmentRequest) },
        { "renew-request.json", typeof(RenewalRequest) },
        { "alias-request.json", typeof(AliasRequest) },
        { "report-request.json", typeof(ReportRequest) },
        { "attempt-detail-request.json", typeof(AttemptDetailRequest) },
        { "disk-usage-request.json", typeof(DiskUsageRequest) },
        { "telemetry-request.json", typeof(TelemetryRequest) },
        { "drift-request.json", typeof(DriftRequest) },
        { "repair-failures-request.json", typeof(RepairFailuresRequest) },
        { "agent-update-report-request.json", typeof(AgentUpdateReportRequest) },
    };

    // The { code } bodies the Agent acts on. The routes build them inline, so HostingTests and AgentUpdateTests compare real responses.
    private static readonly string[] Errors =
    [
        "error-agent-protocol-unsupported.json", "error-attempt-not-found.json", "error-cliproxy-base-url-not-allowed.json",
        "error-agent-update-not-requested.json"
    ];

    private static readonly string[] Responses =
    [
        "enroll-response.json", "renew-response.json", "alias-response.json", "report-response.json", "cliproxy-models-response.json",
        "poll-response-idle.json", "poll-response-requests.json", "poll-response-skills.json", "poll-response-agent-file.json",
        "poll-response-agent-file-removal.json", "poll-response-ai-client-cliproxy.json", "poll-response-ai-client-native.json"
    ];

    [Fact]
    public void Every_fixture_is_checked_here()
    {
        var files = Directory.GetFiles(AgentContract.Directory, "*.json").Select(Path.GetFileName).Order();
        var checkedHere = Requests.Select(x => (string)x[0]).Concat(Responses).Concat(Errors).Order();
        Assert.Equal(checkedHere, files);
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public void Request_fixtures_bind_to_the_Server_request_types_and_lose_nothing(string fixture, Type type)
    {
        // The options of minimal API body binding: unknown members and missing required members are refused.
        var bound = JsonSerializer.Deserialize(AgentContract.Text(fixture), type, AgentContract.Http);
        Assert.NotNull(bound);
        AgentContract.AssertEqual(fixture, JsonSerializer.SerializeToNode(bound, type, AgentContract.Http));
    }

    [Fact]
    public void Enrollment_response_matches_the_fixture()
    {
        // The route stores and delivers these bytes, serialized with the web defaults, so a retried enrollment gets the same answer.
        var response = new EnrollmentResponse(Workspace, Node.Value,
            Guid.Parse("00000000-0000-0000-0000-00000000000c"), Certificate, new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero), 60);
        AgentContract.AssertEqual("enroll-response.json", JsonSerializer.SerializeToNode(response, JsonSerializerOptions.Web));
    }

    [Fact]
    public void Renewal_response_matches_the_fixture()
    {
        var response = new RenewalResponse(Guid.Parse("00000000-0000-0000-0000-00000000000d"), Certificate,
            new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero));
        AgentContract.AssertEqual("renew-response.json", JsonSerializer.SerializeToNode(response, AgentContract.Http));
    }

    [Fact]
    public void Alias_and_report_responses_match_the_fixtures()
    {
        AgentContract.AssertEqual("alias-response.json", JsonSerializer.SerializeToNode(new NodeAliasResult(Node, "studio-mini"), AgentContract.Http));
        AgentContract.AssertEqual("report-response.json",
            JsonSerializer.SerializeToNode(new ReportResult(ReportOutcome.Recorded, ConvergenceState.Failed), AgentContract.Http));
    }

    [Fact]
    public void CLIProxy_model_catalog_matches_the_fixture()
    {
        var catalog = new CliProxySelectedCatalog("https://proxy.example/v1",
        [
            new("claude-sonnet-5-5", ["low", "medium", "high"]),
            new("gpt-6-astra", ["low", "medium", "high", "xhigh"], 272000, 872000, 200000)
        ], true, new(StringComparer.Ordinal)
        {
            ["claude"] = ["claude"],
            ["gpt"] = ["codex", "opencode"],
            ["gemini"] = ["antigravity"],
            ["other"] = ["opencode"]
        });
        AgentContract.AssertEqual("cliproxy-models-response.json", JsonSerializer.SerializeToNode(catalog, AgentContract.Http));
    }

    [Fact]
    public void Poll_responses_without_an_Assignment_match_the_fixtures()
    {
        var requests = new PollResult(null, DiskUsageRequested: true,
            new("0.13.0", Guid.Parse("00000000-0000-0000-0000-00000000000e")));
        AgentContract.AssertEqual("poll-response-idle.json", Poll(new(null)));
        AgentContract.AssertEqual("poll-response-requests.json", Poll(requests));
        // An Agent without the capabilities never sees the optional fields.
        AgentContract.AssertEqual("poll-response-idle.json", Poll(requests, AgentCapabilities.None));
    }

    [Fact]
    public void Poll_responses_of_each_Assignment_kind_match_the_fixtures()
    {
        AgentContract.AssertEqual("poll-response-skills.json", Poll(Assignment("skills", new("home", ".agents/skills"),
            [new("code-review", new string('1', 64), 2048, "fleet.bundle/v1"), new("git-workflow", new string('2', 64), 1024, "fleet.bundle/v1")])));
        AgentContract.AssertEqual("poll-response-agent-file.json", Poll(Assignment("agent-file/claude", new("home", ".claude"), [],
            new AssignmentFile("CLAUDE.md", new string('3', 64), 512, "fleet.file/v1"))));
        AgentContract.AssertEqual("poll-response-agent-file-removal.json", Poll(Assignment("agent-file/codex", new("home", ".codex"), [],
            new AssignmentFile("AGENTS.md", null, null, null))));
        AgentContract.AssertEqual("poll-response-ai-client-cliproxy.json", Poll(Assignment("ai-client/codex", new("home", ".codex"), [],
            aiClient: new("fleet.ai-client/v1", "codex", "cliproxy", "https://proxy.example/v1", "gpt-6-astra"))));
        AgentContract.AssertEqual("poll-response-ai-client-native.json", Poll(Assignment("ai-client/claude", new("home", ".claude"), [],
            aiClient: new("fleet.ai-client/v1", "claude", "native"))));
    }

    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "1" }, true)]
    [InlineData(new[] { "2" }, false)]
    [InlineData(new[] { "0" }, false)]
    [InlineData(new[] { "-1" }, false)]
    [InlineData(new[] { " 1" }, false)]
    [InlineData(new[] { "1.0" }, false)]
    [InlineData(new[] { "one" }, false)]
    [InlineData(new[] { "" }, false)]
    [InlineData(new[] { "1", "1" }, false)]
    public void A_request_without_the_header_is_version_1_and_only_supported_versions_pass(string[] header, bool supported)
    {
        Assert.Equal(supported, AgentProtocolVersion.IsSupported(header));
        Assert.Equal("1-1", AgentProtocolVersion.Supported);
    }

    private static JsonNode? Poll(PollResult result, AgentCapabilities capabilities = AllCapabilities) =>
        JsonSerializer.SerializeToNode(FleetEndpoints.PollResponse(Workspace, Node, result, capabilities, 60), AgentContract.Http);

    private static PollResult Assignment(string name, TargetDescriptor target, IReadOnlyList<AssignmentSkill> skills,
        AssignmentFile? file = null, AiClientAssignment? aiClient = null) =>
        new(new(new(Guid.Parse("00000000-0000-0000-0000-000000000001")), new(Guid.Parse("00000000-0000-0000-0000-000000000002")),
            new(Guid.Parse("00000000-0000-0000-0000-000000000003")), new(Guid.Parse("00000000-0000-0000-0000-000000000004")),
            name, target, skills, file, aiClient));
}

/// <summary>Reads the Agent protocol fixtures copied next to the test assembly from <c>contracts/agent/</c>.</summary>
public static class AgentContract
{
    public static string Directory { get; } = Path.Combine(AppContext.BaseDirectory, "contracts/agent");

    /// <summary>The JSON options of the Server's Agent routes: ASP.NET Core's defaults configured by <see cref="WireJson"/>.</summary>
    public static JsonSerializerOptions Http { get; } = CreateHttpOptions();

    public static string Text(string name) => File.ReadAllText(Path.Combine(Directory, name));

    public static JsonNode Fixture(string name) => JsonNode.Parse(Text(name))!;

    public static void AssertEqual(string fixture, JsonNode? actual)
    {
        var expected = Fixture(fixture);
        Assert.True(JsonNode.DeepEquals(expected, actual),
            $"{fixture} differs from the Server.\nexpected: {expected.ToJsonString()}\nactual:   {actual?.ToJsonString()}");
    }

    private static JsonSerializerOptions CreateHttpOptions()
    {
        var options = new Microsoft.AspNetCore.Http.Json.JsonOptions().SerializerOptions;
        WireJson.Configure(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
