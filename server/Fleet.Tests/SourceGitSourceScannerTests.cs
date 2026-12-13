using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Fleet.Core.Coordination;
using Fleet.Server.Source;

namespace Fleet.Tests;

public sealed class SourceGitSourceScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-source-{Guid.NewGuid():N}");
    private readonly NodeId _nodeId = new(Guid.NewGuid());

    [Fact]
    public async Task Builds_complete_deterministic_bundle_and_resolves_group_precedence()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["z-first", "a-second"]));
        Write(repository, "skills/z-first/shared/SKILL.md", "first");
        Write(repository, "skills/z-first/shared/assets/data.bin", new byte[] { 0, 255, 12, 0 });
        Write(repository, "skills/z-first/shared/run.sh", "#!/bin/sh\n");
        Run(repository, "update-index", "--chmod=+x", "skills/z-first/shared/run.sh");
        Write(repository, "skills/a-second/shared/SKILL.md", "second");
        Commit(repository, "initial");

        var scanner = Scanner(repository);
        var first = Assert.IsType<SourceScanResult.Snapshot>(await scanner.ScanAsync(null, CancellationToken.None));
        var target = Assert.Single(first.Value.Targets, target => target.TargetName == "skills");
        Assert.Equal(_nodeId, target.NodeId);
        Assert.Equal(first.Value.Bundles.Single(x => x.Digest == Assert.Single(target.Skills).BundleDigest).Digest, target.Skills[0].BundleDigest);
        var warning = Assert.Single(first.Value.Warnings, x => x.Code == "duplicate_skill_name");
        Assert.Contains(_nodeId.Value.ToString(), warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture", warning.Message, StringComparison.Ordinal);
        var bytes = first.Value.Bundles.Single(x => x.Digest == target.Skills[0].BundleDigest).Content;
        Assert.Contains(new byte[] { 0, 255, 12, 0 }, bytes.AsSpan());
        Assert.Contains((byte)1, bytes);

        Write(repository, "README.md", "documentation only");
        Commit(repository, "docs");
        var second = Assert.IsType<SourceScanResult.Snapshot>(await scanner.ScanAsync(first.Value.SourceRevision, CancellationToken.None));
        Assert.Equal(first.Value.Bundles.Select(x => x.Digest), second.Value.Bundles.Select(x => x.Digest));
        Assert.IsType<SourceScanResult.Unchanged>(await scanner.ScanAsync(second.Value.SourceRevision, CancellationToken.None));
    }

    [Fact]
    public async Task Empty_or_omitted_groups_select_every_discovered_group_while_values_select_a_subset()
    {
        var secondNodeId = new NodeId(Guid.NewGuid());
        var thirdNodeId = new NodeId(Guid.NewGuid());
        var repository = CreateRepository();
        Write(repository, "fleet.yml", """
            schema: fleet/v1
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
              fixture:
                targets:
                  skills:
                    groups: []
              second:
                targets:
                  skills: {}
              third:
                targets:
                  skills:
                    groups: [beta]
            """);
        Write(repository, "skills/alpha/one/SKILL.md", "one");
        Write(repository, "skills/beta/two/SKILL.md", "two");
        Commit(repository, "discovered skill groups");
        var nodes = new Dictionary<string, NodeId>(StringComparer.Ordinal)
        {
            ["fixture"] = _nodeId,
            ["second"] = secondNodeId,
            ["third"] = thirdNodeId,
        };

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(await new GitSourceScanner(
            repository, Path.Combine(_root, "group-defaults-mirror"), new Nodes(nodes)).ScanAsync(null, CancellationToken.None));
        var targets = snapshot.Value.Targets.Where(x => x.TargetName == "skills").ToDictionary(x => x.NodeId);

        Assert.Equal(["one", "two"], targets[_nodeId].Skills.Select(x => x.Name));
        Assert.Equal(["one", "two"], targets[secondNodeId].Skills.Select(x => x.Name));
        Assert.Equal(["two"], targets[thirdNodeId].Skills.Select(x => x.Name));
    }

    [Fact]
    public async Task Warns_without_blocking_publication_about_skills_paths_agents_refuse()
    {
        var accepted = new[] { ".agents/skills", ".config/skills" };
        var refused = new[] { ".vim/pack/skills", ".config/vim/pack/skills", ".local/share/nvim/site/pack/skills", ".Config/Systemd/skills", ".agents/Skills", ".config", ".\u017fsh/skills" };
        var nodes = accepted.Concat(refused).Select((path, index) => (Alias: $"node-{index}", Path: path, Id: new NodeId(Guid.NewGuid()))).ToArray();
        var repository = CreateRepository();
        Write(repository, "fleet.yml", $$"""
            schema: fleet/v1
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
            {{string.Join('\n', nodes.Select(x => $"  {x.Alias}:\n    targets:\n      skills:\n        path: '{x.Path}'"))}}
            """);
        Write(repository, "skills/alpha/one/SKILL.md", "one");
        Commit(repository, "skills paths");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(await new GitSourceScanner(
            repository, Path.Combine(_root, "refused-path-mirror"),
            new Nodes(nodes.ToDictionary(x => x.Alias, x => x.Id, StringComparer.Ordinal))).ScanAsync(null, CancellationToken.None));

        var warning = Assert.Single(snapshot.Value.Warnings, x => x.Code == "refused_skills_path");
        Assert.Equal(["fleet.yml"], warning.SourceLocations);
        Assert.Contains($"for {refused.Length} Node(s)", warning.Message, StringComparison.Ordinal);
        foreach (var node in nodes)
            Assert.Equal(refused.Contains(node.Path), warning.Message.Contains($"{node.Alias} ({node.Id.Value})={node.Path}", StringComparison.Ordinal));
        Assert.Equal(nodes.Length, snapshot.Value.Targets.Count(x => x.TargetName == "skills"));
    }

    [Fact]
    public async Task Warns_about_every_location_the_agent_protects()
    {
        // The Agent's PROTECTED list is the source of truth; the Server keeps a copy.
        var agent = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agent/targets.rs"));
        var block = Regex.Match(agent, @"const PROTECTED: \[&str; \d+\] = \[(?<items>[^\]]*)\];").Groups["items"].Value;
        var protectedLocations = Regex.Matches(block, "\"(?<path>[^\"]+)\"").Select(x => x.Groups["path"].Value).ToArray();
        Assert.NotEmpty(protectedLocations);
        var nodes = protectedLocations.Select((location, index) => (Alias: $"node-{index}", Path: $"{location}/skills", Id: new NodeId(Guid.NewGuid()))).ToArray();
        var repository = CreateRepository();
        Write(repository, "fleet.yml", $$"""
            schema: fleet/v1
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
            {{string.Join('\n', nodes.Select(x => $"  {x.Alias}:\n    targets:\n      skills:\n        path: '{x.Path}'"))}}
            """);
        Write(repository, "skills/alpha/one/SKILL.md", "one");
        Commit(repository, "protected skills paths");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(await new GitSourceScanner(
            repository, Path.Combine(_root, "protected-path-mirror"),
            new Nodes(nodes.ToDictionary(x => x.Alias, x => x.Id, StringComparer.Ordinal))).ScanAsync(null, CancellationToken.None));

        var warning = Assert.Single(snapshot.Value.Warnings, x => x.Code == "refused_skills_path");
        Assert.Contains($"for {nodes.Length} Node(s)", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Does_not_warn_about_accepted_skills_paths()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        Write(repository, "skills/alpha/one/SKILL.md", "one");
        Commit(repository, "accepted skills path");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.DoesNotContain(snapshot.Value.Warnings, x => x.Code == "refused_skills_path");
    }

    [Theory]
    [InlineData(@".agents/skills\n", false)]
    [InlineData(@".agents/skills\r", false)]
    [InlineData(@".age\tnts/skills", false)]
    [InlineData(@".agents\x01/skills", false)]
    [InlineData(@".agents/skills\x7f", false)]
    [InlineData(@".agents/skills\N", false)]
    [InlineData(@".agents\x9b/skills", false)]
    [InlineData(@".agents/skills\L", false)]
    [InlineData(@".agents\P/skills", false)]
    [InlineData(@".agents/skills\n", true)]
    [InlineData(@".age\tnts/skills", true)]
    [InlineData(@".agents/skills\L", true)]
    public async Task Rejects_a_skills_target_path_with_control_characters(string escapedPath, bool nodeOverride)
    {
        var repository = CreateRepository();
        var path = $"path: \"{escapedPath}\"";
        Write(repository, "fleet.yml", nodeOverride
            ? Manifest([]).Replace("        groups: []\n", $"        groups: []\n        {path}\n", StringComparison.Ordinal)
            : Manifest([]).Replace("    path: .agents/skills\n", $"    {path}\n", StringComparison.Ordinal));
        Commit(repository, "control character in skills path");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Equal(["invalid_target_path"], invalid.Diagnostics.Select(x => x.Code).Distinct());
    }

    [Fact]
    public async Task Rejects_a_block_scalar_skills_target_path_instead_of_trimming_its_newline()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]).Replace(
            "    path: .agents/skills\n", "    path: |\n      .agents/skills\n", StringComparison.Ordinal));
        Commit(repository, "block scalar skills path");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Equal(["invalid_target_path"], invalid.Diagnostics.Select(x => x.Code).Distinct());
    }

    [Theory]
    [InlineData("ref\terence.md")]
    [InlineData("reference.md\n")]
    [InlineData("ref\u001berence.md")]
    [InlineData("reference\u007f.md")]
    [InlineData("reference\u0085.md")]
    [InlineData("reference\u2028.md")]
    [InlineData("reference\u2029.md")]
    public async Task Rejects_a_source_file_path_with_control_characters(string fileName)
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        Write(repository, "skills/stable/review/SKILL.md", "review");
        Write(repository, $"skills/stable/review/{fileName}", "reference");
        Commit(repository, "control character in a file name");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        var diagnostic = Assert.Single(invalid.Diagnostics);
        Assert.Equal("unsafe_path", diagnostic.Code);
        Assert.Equal($"skills/stable/review/{fileName}", diagnostic.Path);
    }

    [Fact]
    public async Task Default_group_selection_uses_group_name_order_for_duplicate_skills()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        Write(repository, "skills/zebra/shared/SKILL.md", "zebra");
        Write(repository, "skills/alpha/shared/SKILL.md", "alpha");
        Commit(repository, "default group precedence");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));
        var skill = Assert.Single(Assert.Single(snapshot.Value.Targets, target => target.TargetName == "skills").Skills);
        var bundle = snapshot.Value.Bundles.Single(x => x.Digest == skill.BundleDigest);

        Assert.True(bundle.Content.AsSpan().EndsWith("alpha"u8));
        Assert.Single(snapshot.Value.Warnings, x => x.Code == "duplicate_skill_name");
    }

    [Fact]
    public async Task Rejects_unknown_and_duplicate_group_selections()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["missing", "missing"]));
        Write(repository, "skills/stable/review/SKILL.md", "review");
        Commit(repository, "invalid group selection");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, x => x.Code == "unknown_group");
        Assert.Contains(invalid.Diagnostics, x => x.Code == "duplicate_group");
    }

    [Fact]
    public async Task A_manifest_without_nodes_reports_missing_nodes_and_keeps_the_previous_reserved_aliases()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", """
            schema: fleet/v2
            targets:
              skills:
                base: home
                path: .agents/skills
            """);
        Commit(repository, "no nodes");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Equal("missing_nodes", Assert.Single(invalid.Diagnostics).Code);
        Assert.Null(invalid.ManifestAliases);
    }

    [Fact]
    public async Task Rejects_the_legacy_groups_directory()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        Write(repository, "groups/stable/review/SKILL.md", "legacy");
        Commit(repository, "legacy skill layout");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, x => x.Code == "legacy_skill_layout");
    }

    [Theory]
    [InlineData("agents")]
    [InlineData("skills")]
    [InlineData("both")]
    public async Task Accepts_a_revision_when_optional_source_directories_are_missing(string missingDirectory)
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        if (missingDirectory is not ("agents" or "both"))
            Write(repository, "agents/personal/AGENTS.md", "personal");
        if (missingDirectory is not ("skills" or "both"))
            Write(repository, "skills/stable/review/SKILL.md", "review");
        Commit(repository, $"omit {missingDirectory} directory");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));
        var target = Assert.Single(snapshot.Value.Targets, target => target.TargetName == "skills");

        Assert.Equal(missingDirectory == "agents" ? ["review"] : [], target.Skills.Select(x => x.Name));
        Assert.DoesNotContain(snapshot.Value.Targets, x => x.File is not null);
    }

    [Fact]
    public async Task Resolves_discovered_agent_sources_to_their_configured_clients()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]).Replace(
            "        groups: []\n",
            "        groups: []\n      agents:\n        - source: personal\n          clients: [codex, opencode]\n        - source: claude-personal\n          clients: [claude]\n",
            StringComparison.Ordinal));
        Write(repository, "agents/personal/AGENTS.md", "# Personal instructions\n");
        Write(repository, "agents/claude-personal/AGENTS.md", "# Claude instructions\n");
        Commit(repository, "configured agent sources");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(await Scanner(repository).ScanAsync(null, CancellationToken.None));
        var fileTargets = snapshot.Value.Targets.Where(x => x.File is not null).ToDictionary(x => x.TargetName);
        Assert.Equal(3, fileTargets.Count);
        Assert.Equal((".codex", "AGENTS.md"), (fileTargets["agent-file/codex"].Descriptor.Path, fileTargets["agent-file/codex"].File!.Name));
        Assert.Equal((".config/opencode", "AGENTS.md"), (fileTargets["agent-file/opencode"].Descriptor.Path, fileTargets["agent-file/opencode"].File!.Name));
        Assert.Equal((".claude", "CLAUDE.md"), (fileTargets["agent-file/claude"].Descriptor.Path, fileTargets["agent-file/claude"].File!.Name));
        Assert.Equal(
            fileTargets["agent-file/codex"].File!.BundleDigest,
            fileTargets["agent-file/opencode"].File!.BundleDigest);
        Assert.NotEqual(
            fileTargets["agent-file/codex"].File!.BundleDigest,
            fileTargets["agent-file/claude"].File!.BundleDigest);
        var contents = snapshot.Value.Bundles.ToDictionary(x => x.Digest, x => Encoding.UTF8.GetString(x.Content));
        Assert.Equal("# Personal instructions\n", contents[fileTargets["agent-file/codex"].File!.BundleDigest!]);
        Assert.Equal("# Claude instructions\n", contents[fileTargets["agent-file/claude"].File!.BundleDigest!]);
    }

    [Fact]
    public async Task Omitted_clients_selects_all_and_an_empty_agents_list_clears_all()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]).Replace(
            "        groups: []\n",
            "        groups: []\n      agents:\n        - source: personal\n",
            StringComparison.Ordinal));
        Write(repository, "agents/personal/AGENTS.md", "# Personal instructions\n");
        Commit(repository, "all clients");
        var scanner = Scanner(repository);

        var defaults = Assert.IsType<SourceScanResult.Snapshot>(await scanner.ScanAsync(null, CancellationToken.None));
        var defaultFiles = defaults.Value.Targets.Where(x => x.File is not null).ToArray();
        Assert.Equal(4, defaultFiles.Length);
        Assert.All(defaultFiles, target => Assert.NotNull(target.File!.BundleDigest));

        Write(repository, "fleet.yml", Manifest([]).Replace(
            "        groups: []\n",
            "        groups: []\n      agents: []\n",
            StringComparison.Ordinal));
        Commit(repository, "clear all agent files");
        var cleared = Assert.IsType<SourceScanResult.Snapshot>(await scanner.ScanAsync(defaults.Value.SourceRevision, CancellationToken.None));
        var clearedFiles = cleared.Value.Targets.Where(x => x.File is not null).ToArray();
        Assert.Equal(4, clearedFiles.Length);
        Assert.All(clearedFiles, target => Assert.NotNull(target.File!.BundleDigest));
        var emptyBundle = Assert.Single(cleared.Value.Bundles, bundle => bundle.Content.Length == 0);
        Assert.Empty(emptyBundle.Content);
        Assert.All(clearedFiles, target => Assert.Equal(emptyBundle.Digest, target.File!.BundleDigest));
    }

    [Fact]
    public async Task A_nonempty_agents_list_leaves_unselected_clients_unmanaged()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]).Replace(
            "        groups: []\n",
            "        groups: []\n      agents:\n        - source: personal\n          clients: [codex]\n",
            StringComparison.Ordinal));
        Write(repository, "agents/personal/AGENTS.md", "# Personal instructions\n");
        Commit(repository, "codex only");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        var target = Assert.Single(snapshot.Value.Targets, x => x.File is not null);
        Assert.Equal("agent-file/codex", target.TargetName);
        Assert.Equal("# Personal instructions\n",
            Encoding.UTF8.GetString(Assert.Single(snapshot.Value.Bundles).Content));
    }

    [Fact]
    public async Task Missing_agents_target_does_not_manage_agent_files()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        Write(repository, "agents/personal/AGENTS.md", "# Available but unassigned\n");
        Commit(repository, "unassigned source");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.DoesNotContain(snapshot.Value.Targets, target => target.File is not null);
    }

    [Theory]
    [InlineData("fleet/v1", "      agents:\n        - source: personal\n          clients: [claude]\n")]
    [InlineData("fleet/v1", "      agents:\n        - source: personal\n          clients: [codex, claude]\n")]
    [InlineData("fleet/v1", "      agents:\n        - source: personal\n")]
    [InlineData("fleet/v1", "      agents:\n        - source: personal\n          clients: [codex, opencode]\n")]
    [InlineData("fleet/v1", "      agents: []\n")]
    [InlineData("fleet/v1", "")]
    [InlineData("fleet/v2", "")]
    [InlineData("fleet/v2", "      agents: []\n")]
    [InlineData("fleet/v2", "      ai-clients:\n        codex:\n          mode: native\n")]
    [InlineData("fleet/v2", "      ai-clients:\n        claude:\n          mode: native\n")]
    [InlineData("fleet/v2", "      ai-clients:\n        claude:\n          mode: cliproxy\n")]
    [InlineData("fleet/v2", "      agents:\n        - source: personal\n          clients: [claude]\n      ai-clients:\n        claude:\n          mode: native\n")]
    [InlineData("fleet/v3", "")]
    [InlineData("fleet/v3", "      ai-clients:\n        claude:\n          mode: cliproxy\n")]
    public async Task Claude_receives_the_same_resolved_skills_independently_of_other_targets(string schema, string nodeTargets)
    {
        var repository = CreateRepository();
        var manifest = Manifest(["preferred", "fallback"]).Replace("schema: fleet/v1", $"schema: {schema}", StringComparison.Ordinal);
        if (schema != "fleet/v1")
            manifest = manifest.Replace($"schema: {schema}\n", $"schema: {schema}\ncliproxy:\n  base-url: https://proxy.example/v1\n", StringComparison.Ordinal);
        Write(repository, "fleet.yml", manifest + nodeTargets);
        Write(repository, "agents/personal/AGENTS.md", "# Personal instructions\n");
        Write(repository, "skills/preferred/review/SKILL.md", "# Preferred review\n");
        Write(repository, "skills/fallback/review/SKILL.md", "# Fallback review\n");
        Write(repository, "skills/fallback/deploy/SKILL.md", "# Deploy\n");
        Commit(repository, "client-specific skills");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        var shared = Assert.Single(snapshot.Value.Targets, target => target.TargetName == "skills");
        Assert.Equal(".agents/skills", shared.Descriptor.Path);
        Assert.Equal(["review", "deploy"], shared.Skills.Select(skill => skill.Name));
        var claude = Assert.Single(snapshot.Value.Targets, target => target.TargetName == "skills/claude");
        Assert.Equal(_nodeId, claude.NodeId);
        Assert.Equal(new TargetDescriptor("home", ".claude/skills"), claude.Descriptor);
        Assert.Equal(shared.Skills, claude.Skills);
    }

    [Theory]
    [InlineData("fleet/v1", "")]
    [InlineData("fleet/v1", "      agents:\n        - source: personal\n          clients: [claude]\n")]
    [InlineData("fleet/v2", "")]
    [InlineData("fleet/v2", "      ai-clients:\n        claude:\n          mode: native\n")]
    [InlineData("fleet/v3", "")]
    [InlineData("fleet/v3", "      ai-clients:\n        claude:\n          mode: native\n")]
    public async Task Exclude_Claude_inherits_the_default_and_allows_node_overrides(string schema, string nodeTargets)
    {
        var repository = CreateRepository();
        Write(repository, "agents/personal/AGENTS.md", "# Personal instructions\n");
        Write(repository, "skills/stable/review/SKILL.md", "# Review\n");
        foreach (var (defaultValue, nodeValue, excluded) in new (bool?, bool?, bool)[]
        {
            (null, null, false),
            (false, null, false),
            (true, null, true),
            (null, false, false),
            (null, true, true),
            (false, true, true),
            (true, false, false),
            (true, true, true),
        })
        {
            var manifest = Manifest([]).Replace("schema: fleet/v1", $"schema: {schema}", StringComparison.Ordinal);
            if (defaultValue is { } defaultExclude)
                manifest = manifest.Replace("    path: .agents/skills\n",
                    $"    path: .agents/skills\n    excludeClaude: {defaultExclude.ToString().ToLowerInvariant()}\n", StringComparison.Ordinal);
            if (nodeValue is { } nodeExclude)
                manifest = manifest.Replace("        groups: []\n",
                    $"        groups: []\n        excludeClaude: {nodeExclude.ToString().ToLowerInvariant()}\n", StringComparison.Ordinal);
            Write(repository, "fleet.yml", manifest + nodeTargets);
            Commit(repository, "Claude skills exclusion");

            var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
                await Scanner(repository).ScanAsync(null, CancellationToken.None));

            var shared = Assert.Single(snapshot.Value.Targets, target => target.TargetName == "skills");
            Assert.Equal("review", Assert.Single(shared.Skills).Name);
            var claude = Assert.Single(snapshot.Value.Targets, target => target.TargetName == "skills/claude");
            Assert.Equal(new TargetDescriptor("home", ".claude/skills"), claude.Descriptor);
            Assert.Equal(excluded ? [] : shared.Skills, claude.Skills);
            Assert.Equal(nodeTargets.Contains("      agents:", StringComparison.Ordinal),
                snapshot.Value.Targets.Any(target => target.TargetName == "agent-file/claude"));
            Assert.Equal(nodeTargets.Contains("      ai-clients:", StringComparison.Ordinal),
                snapshot.Value.Targets.Any(target => target.TargetName == "ai-client/claude"));
        }
    }

    [Theory]
    [InlineData("fleet/v1", "    path: .agents/skills\n")]
    [InlineData("fleet/v1", "        groups: []\n")]
    [InlineData("fleet/v2", "    path: .agents/skills\n")]
    [InlineData("fleet/v2", "        groups: []\n")]
    [InlineData("fleet/v3", "    path: .agents/skills\n")]
    [InlineData("fleet/v3", "        groups: []\n")]
    public async Task Exclude_Claude_rejects_non_boolean_values(string schema, string location)
    {
        var repository = CreateRepository();
        var manifest = Manifest([]).Replace("schema: fleet/v1", $"schema: {schema}", StringComparison.Ordinal);
        var indentation = location[..location.IndexOf(location.TrimStart(), StringComparison.Ordinal)];
        Write(repository, "fleet.yml", manifest.Replace(location,
            $"{location}{indentation}excludeClaude: not-a-boolean\n", StringComparison.Ordinal));
        Commit(repository, "invalid Claude exclusion");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "invalid_manifest");
    }

    [Theory]
    [InlineData("fleet/v1", false)]
    [InlineData("fleet/v1", true)]
    [InlineData("fleet/v2", false)]
    [InlineData("fleet/v2", true)]
    [InlineData("fleet/v3", false)]
    [InlineData("fleet/v3", true)]
    public async Task A_skills_target_already_in_the_Claude_directory_is_not_duplicated(string schema, bool excludeClaude)
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]).Replace("schema: fleet/v1", $"schema: {schema}", StringComparison.Ordinal).Replace(
            "        groups: []\n",
            $"        groups: []\n        path: .claude/skills\n        excludeClaude: {excludeClaude.ToString().ToLowerInvariant()}\n",
            StringComparison.Ordinal));
        Write(repository, "skills/stable/review/SKILL.md", "# Review\n");
        Commit(repository, "existing Claude skills destination");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        var target = Assert.Single(snapshot.Value.Targets, target => target.TargetName == "skills");
        Assert.Equal(".claude/skills", target.Descriptor.Path);
        Assert.Equal(excludeClaude ? [] : ["review"], target.Skills.Select(skill => skill.Name));
        // The Claude directory is already the source, so no duplicate skills/claude target is emitted.
        Assert.DoesNotContain(snapshot.Value.Targets, target => target.TargetName == "skills/claude");
        var antigravity = Assert.Single(snapshot.Value.Targets, target => target.TargetName == "skills/antigravity");
        Assert.Equal(".gemini/config/skills", antigravity.Descriptor.Path);
    }

    [Fact]
    public async Task Target_publishers_keep_registered_action_order()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", """
            schema: fleet/v2
            cliproxy:
              base-url: https://proxy.example
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
              fixture:
                targets:
                  skills:
                    groups: []
                  agents:
                    - source: personal
                      clients: [codex, claude]
                  ai-clients:
                    codex:
                      mode: cliproxy
                      model: gpt-6-astra
            """);
        Write(repository, "agents/personal/AGENTS.md", "# Personal instructions\n");
        Commit(repository, "all registered target publishers");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Equal(
            ["skills", "skills/claude", "skills/antigravity", "agent-file/claude", "agent-file/codex", "ai-client/codex"],
            snapshot.Value.Targets.Select(target => target.TargetName));
    }

    [Theory]
    [InlineData("https://proxy.example", null, true)]
    [InlineData("https://proxy.example/v1/", "https://proxy.example", true)]
    [InlineData("https://attacker.example/v1", "https://proxy.example/v1", false)]
    public async Task With_an_allowlist_only_allowed_CLIProxy_base_urls_are_accepted(string baseUrl, string? allowed, bool accepted)
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", $$"""
            schema: fleet/v2
            cliproxy:
              base-url: {{baseUrl}}
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
              fixture:
                targets:
                  skills:
                    groups: []
                  ai-clients:
                    codex:
                      mode: cliproxy
            """);
        Commit(repository, "proxy endpoint");

        var limits = new SourceLimits(AllowedCliProxyBaseUrls: CliProxyRules.Allowlist(allowed is null ? [] : [allowed]));
        var result = await new GitSourceScanner(repository, Path.Combine(_root, $"mirror-{Guid.NewGuid():N}"), new Nodes(_nodeId), limits)
            .ScanAsync(null, CancellationToken.None);

        if (accepted) Assert.IsType<SourceScanResult.Snapshot>(result);
        else
            Assert.Equal("cliproxy_base_url_not_allowed",
                Assert.Single(Assert.IsType<SourceScanResult.Invalid>(result).Diagnostics).Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fleet_v2_builds_typed_AI_client_targets_and_normalizes_the_proxy_endpoint(bool explicitModel)
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", """
            schema: fleet/v2
            cliproxy:
              base-url: https://proxy.hlab.alpetxino.com/
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
              fixture:
                targets:
                  skills:
                    groups: []
                  ai-clients:
                    codex:
                      mode: cliproxy
                      model: gpt-6-astra
                    opencode:
                      mode: native
                    claude:
                      mode: cliproxy
            """);
        if (!explicitModel)
        {
            var path = Path.Combine(repository, "fleet.yml");
            Write(repository, "fleet.yml", File.ReadAllText(path).Replace("model: gpt-6-astra", ""));
        }
        Commit(repository, "v2 AI clients");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));
        var targets = snapshot.Value.Targets.Where(target => target.AiClient is not null).ToDictionary(target => target.TargetName);

        var codex = targets["ai-client/codex"];
        Assert.Equal(("home", ".codex"), (codex.Descriptor.Base, codex.Descriptor.Path));
        Assert.Equal(new AiClientAssignment("fleet.ai-client/v1", "codex", "cliproxy",
            "https://proxy.hlab.alpetxino.com/v1", explicitModel ? "gpt-6-astra" : null), codex.AiClient);
        var opencode = targets["ai-client/opencode"];
        Assert.Equal(("home", ".config/opencode"), (opencode.Descriptor.Base, opencode.Descriptor.Path));
        Assert.Equal(new AiClientAssignment("fleet.ai-client/v1", "opencode", "native"), opencode.AiClient);
        var claude = targets["ai-client/claude"];
        Assert.Equal(("home", ".claude"), (claude.Descriptor.Base, claude.Descriptor.Path));
        Assert.Equal(new AiClientAssignment("fleet.ai-client/v1", "claude", "cliproxy",
            "https://proxy.hlab.alpetxino.com/v1"), claude.AiClient);
    }

    [Fact]
    public async Task Fleet_v1_remains_strict_and_rejects_v2_fields()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]).Replace(
            "schema: fleet/v1\n",
            "schema: fleet/v1\ncliproxy: { base-url: https://proxy.example/ }\n",
            StringComparison.Ordinal));
        Commit(repository, "v2 field in v1");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Equal("invalid_manifest", Assert.Single(invalid.Diagnostics).Code);
    }

    [Fact]
    public async Task Fleet_v2_validates_AI_client_modes_models_and_proxy_URLs()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", """
            schema: fleet/v2
            cliproxy:
              base-url: http://user:password@proxy.example/v1?unsafe=true
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
              fixture:
                targets:
                  skills:
                    groups: []
                  ai-clients:
                    codex:
                      mode: cliproxy
                    opencode:
                      mode: native
                      model: forbidden
                    unknown:
                      mode: native
            """);
        Commit(repository, "invalid v2 AI clients");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "invalid_cliproxy_base_url");
        Assert.DoesNotContain(invalid.Diagnostics, diagnostic => diagnostic.Code == "missing_ai_client_model");
        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "invalid_ai_client_model");
        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "unknown_ai_client");
    }

    [Theory]
    [InlineData("\" gpt-6 \"")]
    [InlineData("\"gpt model\"")]
    [InlineData("gpt-六")]
    public async Task Fleet_v2_rejects_model_identifiers_the_Agent_cannot_use(string yamlModel)
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", $$"""
            schema: fleet/v2
            cliproxy:
              base-url: https://proxy.example/v1
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
              fixture:
                targets:
                  skills:
                    groups: []
                  ai-clients:
                    codex:
                      mode: cliproxy
                      model: {{yamlModel}}
            """);
        Commit(repository, "invalid AI client model identifier");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "invalid_ai_client_model");
    }

    [Fact]
    public async Task Fleet_v3_applies_default_targets_to_every_listed_node_and_lets_nodes_override_them()
    {
        var bb = new NodeId(Guid.NewGuid());
        var slimbook = new NodeId(Guid.NewGuid());
        var repository = CreateRepository();
        Write(repository, "fleet.yml", """
            schema: fleet/v3

            cliproxy:
              base-url: https://proxy.example/v1

            targets:
              skills:
                base: home
                path: .agents/skills
                groups:
                  - production
                  - testing
              agents:
                - source: mins
                  clients:
                    - claude
                    - codex
                    - opencode
              ai-clients:
                codex:
                  mode: cliproxy
                opencode:
                  mode: cliproxy
                claude:
                  mode: cliproxy

            nodes:
              fixture:

              bb:
                targets:
                  skills:
                    groups:
                      - t3
                  agents:
                    - source: mins
                      clients:
                        - claude
                  ai-clients:
                    claude:
                      mode: native

              slimbook:
                targets: {}
            """);
        Write(repository, "agents/mins/AGENTS.md", "# Mins\n");
        Write(repository, "skills/production/deploy/SKILL.md", "deploy");
        Write(repository, "skills/testing/check/SKILL.md", "check");
        Write(repository, "skills/t3/thread/SKILL.md", "thread");
        Commit(repository, "fleet v3 defaults");
        var nodes = new Dictionary<string, NodeId>(StringComparer.Ordinal)
        {
            ["fixture"] = _nodeId,
            ["bb"] = bb,
            ["slimbook"] = slimbook,
        };

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(await new GitSourceScanner(
            repository, Path.Combine(_root, "v3-defaults-mirror"), new Nodes(nodes)).ScanAsync(null, CancellationToken.None));
        string[] Names(NodeId node, string prefix) => snapshot.Value.Targets
            .Where(target => target.NodeId == node && target.TargetName.StartsWith(prefix, StringComparison.Ordinal))
            .Select(target => target.TargetName).ToArray();
        SnapshotTarget Target(NodeId node, string name) =>
            Assert.Single(snapshot.Value.Targets, target => target.NodeId == node && target.TargetName == name);

        foreach (var node in new[] { _nodeId, slimbook })
        {
            Assert.Equal(".agents/skills", Target(node, "skills").Descriptor.Path);
            Assert.Equal(["deploy", "check"], Target(node, "skills").Skills.Select(skill => skill.Name));
            Assert.Equal(["agent-file/claude", "agent-file/codex", "agent-file/opencode"], Names(node, "agent-file/"));
            Assert.Equal(["ai-client/claude", "ai-client/codex", "ai-client/opencode"], Names(node, "ai-client/"));
            Assert.All(snapshot.Value.Targets.Where(target => target.NodeId == node && target.AiClient is not null),
                target => Assert.Equal(("cliproxy", "https://proxy.example/v1"), (target.AiClient!.Mode, target.AiClient.BaseUrl)));
        }

        Assert.Equal(".agents/skills", Target(bb, "skills").Descriptor.Path);
        Assert.Equal(["thread"], Target(bb, "skills").Skills.Select(skill => skill.Name));
        Assert.Equal(["agent-file/claude"], Names(bb, "agent-file/"));
        Assert.Equal(["ai-client/claude", "ai-client/codex", "ai-client/opencode"], Names(bb, "ai-client/"));
        Assert.Equal(new AiClientAssignment("fleet.ai-client/v1", "claude", "native"), Target(bb, "ai-client/claude").AiClient);
        Assert.Equal("cliproxy", Target(bb, "ai-client/codex").AiClient!.Mode);
    }

    [Fact]
    public async Task Fleet_v3_nodes_remove_defaults_with_explicit_nulls()
    {
        var second = new NodeId(Guid.NewGuid());
        var third = new NodeId(Guid.NewGuid());
        var repository = CreateRepository();
        Write(repository, "fleet.yml", """
            schema: fleet/v3
            cliproxy:
              base-url: https://proxy.example/v1
            targets:
              skills:
                base: home
                path: .agents/skills
                groups: [production]
              agents:
                - source: mins
              ai-clients:
                codex:
                  mode: cliproxy
                  model: default-model
                claude:
                  mode: cliproxy
            nodes:
              fixture:
                targets:
                  skills:
                    path: .codex/skills
                    groups: []
                  agents: ~
                  ai-clients:
                    codex:
                      mode: cliproxy
                      model: node-model
                    claude: ~
              second:
                targets:
                  agents: []
                  ai-clients: ~
              third:
                targets:
                  ai-clients: {}
            """);
        Write(repository, "agents/mins/AGENTS.md", "# Mins\n");
        Write(repository, "skills/production/deploy/SKILL.md", "deploy");
        Write(repository, "skills/testing/check/SKILL.md", "check");
        Commit(repository, "fleet v3 removals");
        var nodes = new Dictionary<string, NodeId>(StringComparer.Ordinal)
        {
            ["fixture"] = _nodeId,
            ["second"] = second,
            ["third"] = third,
        };

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(await new GitSourceScanner(
            repository, Path.Combine(_root, "v3-removal-mirror"), new Nodes(nodes)).ScanAsync(null, CancellationToken.None));
        SnapshotTarget[] Targets(NodeId node) => snapshot.Value.Targets.Where(target => target.NodeId == node).ToArray();

        var fixtureSkills = Assert.Single(Targets(_nodeId), target => target.TargetName == "skills");
        Assert.Equal(".codex/skills", fixtureSkills.Descriptor.Path);
        Assert.Equal(["check", "deploy"], fixtureSkills.Skills.Select(skill => skill.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Targets(_nodeId), target => target.File is not null);
        var codex = Assert.Single(Targets(_nodeId), target => target.AiClient is not null);
        Assert.Equal(new AiClientAssignment("fleet.ai-client/v1", "codex", "cliproxy", "https://proxy.example/v1", "node-model"), codex.AiClient);

        Assert.Equal(["deploy"], Assert.Single(Targets(second), target => target.TargetName == "skills").Skills.Select(skill => skill.Name));
        var emptyFiles = Targets(second).Where(target => target.File is not null).ToArray();
        Assert.Equal(4, emptyFiles.Length);
        var emptyBundle = Assert.Single(snapshot.Value.Bundles, bundle => bundle.Digest == emptyFiles.Select(target => target.File!.BundleDigest).Distinct().Single());
        Assert.Equal(0, emptyBundle.Size);
        Assert.DoesNotContain(Targets(second), target => target.AiClient is not null);

        Assert.Equal(["ai-client/claude", "ai-client/codex"],
            Targets(third).Where(target => target.AiClient is not null).Select(target => target.TargetName));
        Assert.Equal("default-model", Assert.Single(Targets(third), target => target.TargetName == "ai-client/codex").AiClient!.Model);
    }

    [Theory]
    [InlineData("  agents:\n    - source: missing\n", "unknown_agent_source")]
    [InlineData("  ai-clients:\n    claude:\n      mode: proxy\n", "invalid_ai_client_mode")]
    [InlineData("  ai-clients:\n    claude:\n      mode: cliproxy\n", "invalid_cliproxy_base_url")]
    [InlineData("  unknown: true\n", "invalid_manifest")]
    public async Task Fleet_v3_validates_defaults_through_the_nodes_that_inherit_them(string defaults, string code)
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml",
            "schema: fleet/v3\ntargets:\n  skills:\n    base: home\n    path: .agents/skills\n" + defaults + "nodes:\n  fixture:\n");
        Write(repository, "agents/mins/AGENTS.md", "# Mins\n");
        Commit(repository, "invalid fleet v3 defaults");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == code);
    }

    [Fact]
    public async Task Different_nodes_can_select_different_agent_sources()
    {
        var secondNodeId = new NodeId(Guid.NewGuid());
        var repository = CreateRepository();
        Write(repository, "fleet.yml", """
            schema: fleet/v1
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
              fixture:
                targets:
                  skills:
                    groups: []
                  agents:
                    - source: personal
                      clients: [codex]
              second:
                targets:
                  skills:
                    groups: []
                  agents:
                    - source: work
                      clients: [codex]
            """);
        Write(repository, "agents/personal/AGENTS.md", "personal");
        Write(repository, "agents/work/AGENTS.md", "work");
        Commit(repository, "different node sources");
        var nodes = new Dictionary<string, NodeId>(StringComparer.Ordinal)
        {
            ["fixture"] = _nodeId,
            ["second"] = secondNodeId,
        };

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(await new GitSourceScanner(
            repository, Path.Combine(_root, "two-node-mirror"), new Nodes(nodes)).ScanAsync(null, CancellationToken.None));
        var codexTargets = snapshot.Value.Targets.Where(x => x.TargetName == "agent-file/codex").ToDictionary(x => x.NodeId);

        Assert.NotEqual(codexTargets[_nodeId].File!.BundleDigest, codexTargets[secondNodeId].File!.BundleDigest);
    }

    [Fact]
    public async Task Rejects_unknown_sources_clients_and_duplicate_client_assignments()
    {
        var repository = CreateRepository();
        Write(repository, "agents/personal/AGENTS.md", "personal");
        Write(repository, "fleet.yml", Manifest([]).Replace(
            "        groups: []\n",
            "        groups: []\n      agents:\n        - source: missing\n          clients: [unknown]\n        - source: personal\n          clients: [codex, codex]\n        - source: personal\n          clients: []\n",
            StringComparison.Ordinal));
        Commit(repository, "invalid agent targets");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await Scanner(repository).ScanAsync(null, CancellationToken.None));
        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "unknown_agent_source");
        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "unknown_agent_client");
        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "duplicate_agent_client");
        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == "empty_agent_clients");
    }

    [Fact]
    public async Task Rejects_unrecognized_files_in_the_agents_directory()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        Write(repository, "agents/personal/notes.md", "wrong filename");
        Commit(repository, "invalid agent file");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(
            await Scanner(repository).ScanAsync(null, CancellationToken.None));

        var diagnostic = Assert.Single(invalid.Diagnostics, x => x.Code == "unexpected_agent_file");
        Assert.Equal("agents/personal/notes.md", diagnostic.Path);
        Assert.Contains(invalid.Diagnostics, x => x.Code == "missing_agent_instructions");
    }

    [Fact]
    public async Task Rejects_a_legacy_group_catalog_without_replacing_a_snapshot()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["stable"]));
        Write(repository, "skills/stable/review/SKILL.md", "valid");
        Commit(repository, "valid");
        var scanner = Scanner(repository);
        var accepted = Assert.IsType<SourceScanResult.Snapshot>(await scanner.ScanAsync(null, CancellationToken.None));

        Write(repository, "fleet.yml", Manifest(["stable"]).Replace(
            "schema: fleet/v1\n",
            "schema: fleet/v1\ngroups: [stable]\n",
            StringComparison.Ordinal));
        Commit(repository, "invalid");
        var invalid = Assert.IsType<SourceScanResult.Invalid>(await scanner.ScanAsync(accepted.Value.SourceRevision, CancellationToken.None));
        Assert.Contains(invalid.Diagnostics, x => x.Code == "invalid_manifest");
    }

    [Fact]
    public async Task Rejects_symlinks_missing_skill_manifest_and_unknown_node_aliases()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["stable"], "Fixture"));
        Write(repository, "skills/stable/review/content.txt", "content");
        File.CreateSymbolicLink(Path.Combine(repository, "skills/stable/review/link"), "content.txt");
        Run(repository, "add", "skills/stable/review/link");
        Commit(repository, "invalid tree");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await Scanner(repository).ScanAsync(null, CancellationToken.None));
        Assert.Contains(invalid.Diagnostics, x => x.Code == "unsafe_entry_type");
        Assert.Contains(invalid.Diagnostics, x => x.Code == "unknown_node");
    }

    [Fact]
    public async Task Rejects_legacy_node_ids()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]).Replace("fixture:\n", $"fixture:\n    id: {_nodeId.Value}\n", StringComparison.Ordinal));
        Commit(repository, "legacy node id");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Equal("invalid_manifest", Assert.Single(invalid.Diagnostics).Code);
    }

    [Fact]
    public async Task Rejects_duplicate_node_alias_keys()
    {
        var repository = CreateRepository();
        var duplicate = Manifest([]) + "  fixture:\n    targets:\n      skills:\n        groups: []\n";
        Write(repository, "fleet.yml", duplicate);
        Commit(repository, "duplicate node alias");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await Scanner(repository).ScanAsync(null, CancellationToken.None));

        Assert.Equal("invalid_manifest", Assert.Single(invalid.Diagnostics).Code);
    }

    [Fact]
    public async Task Rejects_colliding_directory_prefixes()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["stable"]));
        Write(repository, "skills/stable/review/SKILL.md", "review");
        Write(repository, "skills/stable/review/refs/A/one.txt", "one");
        Write(repository, "skills/stable/review/refs/a/two.txt", "two");
        Commit(repository, "colliding prefixes");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await Scanner(repository).ScanAsync(null, CancellationToken.None));
        Assert.Contains(invalid.Diagnostics, x => x.Code == "path_collision");
    }

    [Fact]
    public async Task Rejects_yaml_aliases_without_returning_manifest_content()
    {
        var repository = CreateRepository();
        var secret = "do-not-return-this-value";
        Write(repository, "fleet.yml", $"schema: &schema fleet/v1\ntargets: {{ skills: {{ base: home, path: .agents/skills }} }}\nnodes: {{ copied: *schema }}\n# {secret}\n");
        Commit(repository, "alias");

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await Scanner(repository).ScanAsync(null, CancellationToken.None));
        var diagnostic = Assert.Single(invalid.Diagnostics);
        Assert.Equal("invalid_manifest", diagnostic.Code);
        Assert.DoesNotContain(secret, diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rejects_a_skill_whose_encoded_bundle_exceeds_the_bundle_limit()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["stable"]));
        Write(repository, "skills/stable/review/SKILL.md", "small source file");
        Commit(repository, "bundle overhead exceeds test limit");

        var limits = new SourceLimits(MaxBundleBytes: 16);
        var scanner = new GitSourceScanner(repository, Path.Combine(_root, "small-bundle-mirror"), new Nodes(_nodeId), limits);
        var invalid = Assert.IsType<SourceScanResult.Invalid>(await scanner.ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, x => x.Code == "bundle_too_large");
    }

    [Fact]
    public async Task Rejects_a_nonpositive_agent_instruction_limit()
    {
        var scanner = new GitSourceScanner(
            "unused",
            Path.Combine(_root, "invalid-limit-mirror"),
            new Nodes(_nodeId),
            new SourceLimits(MaxAgentInstructionsBytes: 0));

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await scanner.ScanAsync(null, CancellationToken.None));

        Assert.Equal("git_source_failure", Assert.Single(invalid.Diagnostics).Code);
    }

    [Fact]
    public async Task Rejects_a_symbolic_link_mirror_and_an_unsupported_remote_protocol()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        Commit(repository, "source");
        var linkedMirror = Path.Combine(_root, "linked-mirror");
        Directory.CreateSymbolicLink(linkedMirror, repository);

        var linked = new GitSourceScanner(repository, linkedMirror, new Nodes(_nodeId));
        var linkedResult = Assert.IsType<SourceScanResult.Invalid>(await linked.ScanAsync(null, CancellationToken.None));
        Assert.Equal("git_source_failure", Assert.Single(linkedResult.Diagnostics).Code);

        var unsupported = new GitSourceScanner("http://example.invalid/source.git", Path.Combine(_root, "http-mirror"), new Nodes(_nodeId));
        var unsupportedResult = Assert.IsType<SourceScanResult.Invalid>(await unsupported.ScanAsync(null, CancellationToken.None));
        Assert.Equal("git_source_failure", Assert.Single(unsupportedResult.Diagnostics).Code);

        var credentialUrl = new GitSourceScanner("https://token@example.invalid/source.git", Path.Combine(_root, "credential-mirror"), new Nodes(_nodeId));
        var credentialResult = Assert.IsType<SourceScanResult.Invalid>(await credentialUrl.ScanAsync(null, CancellationToken.None));
        Assert.Equal("git_source_failure", Assert.Single(credentialResult.Diagnostics).Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "credential-mirror")));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task Applies_private_mirror_permissions_and_rejects_an_oversized_completed_mirror()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest([]));
        Commit(repository, "source");
        var mirror = Path.Combine(_root, "bounded-mirror");
        var scanner = new GitSourceScanner(repository, mirror, new Nodes(_nodeId), new SourceLimits(MaxMirrorBytes: 1));

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await scanner.ScanAsync(null, CancellationToken.None));

        Assert.Equal("git_source_failure", Assert.Single(invalid.Diagnostics).Code);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(mirror));
    }

    [Fact]
    public async Task Rejects_duplicate_warnings_that_exceed_the_location_bound()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["one", "two", "three"]));
        foreach (var group in new[] { "one", "two", "three" })
            Write(repository, $"skills/{group}/shared/SKILL.md", group);
        Commit(repository, "too many duplicate locations");
        var scanner = new GitSourceScanner(repository, Path.Combine(_root, "warning-mirror"), new Nodes(_nodeId),
            new SourceLimits(MaxWarningLocations: 2));

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await scanner.ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, x => x.Code == "warning_too_large");
    }

    [Fact]
    public async Task Rejects_a_warning_message_that_exceeds_the_coordination_contract()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["one", "two"]));
        Write(repository, "skills/one/shared/SKILL.md", "one");
        Write(repository, "skills/two/shared/SKILL.md", "two");
        Commit(repository, "warning message bound");
        var scanner = new GitSourceScanner(repository, Path.Combine(_root, "warning-message-mirror"), new Nodes(_nodeId),
            new SourceLimits(MaxWarningMessageChars: 32));

        var invalid = Assert.IsType<SourceScanResult.Invalid>(await scanner.ScanAsync(null, CancellationToken.None));

        Assert.Contains(invalid.Diagnostics, x => x.Code == "warning_too_large");
    }

    [Fact]
    public async Task Blob_batch_reads_several_blobs_through_one_process()
    {
        var repository = CreateRepository();
        Write(repository, "text.md", "first\n");
        Write(repository, "data.bin", new byte[] { 0, 10, 255, 10, 0 });
        Write(repository, "empty", Array.Empty<byte>());
        Commit(repository, "blobs");

        await using var blobs = BlobBatch(repository);
        Assert.Equal("first\n"u8.ToArray(), await blobs.ReadBlobAsync(ObjectId(repository, "text.md"), 6, CancellationToken.None));
        Assert.Equal(new byte[] { 0, 10, 255, 10, 0 }, await blobs.ReadBlobAsync(ObjectId(repository, "data.bin"), 5, CancellationToken.None));
        Assert.Empty(await blobs.ReadBlobAsync(ObjectId(repository, "empty"), 0, CancellationToken.None));
        Assert.Equal("first\n"u8.ToArray(), await blobs.ReadBlobAsync(ObjectId(repository, "text.md"), 6, CancellationToken.None));
        AssertBatchProcesses(1, repository);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("tree")]
    [InlineData("commit")]
    [InlineData("over_limit")]
    public async Task Blob_batch_fails_and_stops_git_for_a_missing_object_another_type_or_an_oversized_blob(string kind)
    {
        var repository = CreateRepository();
        Write(repository, "skills/one/file.md", "twelve bytes");
        Commit(repository, "blobs");
        var file = ObjectId(repository, "skills/one/file.md");
        var (objectId, limit) = kind switch
        {
            "missing" => (new string('0', file.Length - 1) + "1", 64L),
            "tree" => (ObjectId(repository, "skills"), 64L),
            "commit" => (Output(repository, "rev-parse", "HEAD"), 4096L),
            _ => (file, 11L),
        };

        await using var blobs = BlobBatch(repository);
        Assert.Equal("twelve bytes"u8.ToArray(), await blobs.ReadBlobAsync(file, 12, CancellationToken.None));
        var failure = await Assert.ThrowsAsync<GitSourceException>(() => blobs.ReadBlobAsync(objectId, limit, CancellationToken.None));

        Assert.Equal(kind == "over_limit" ? "git output exceeded its configured byte limit." : "git cat-file did not return the requested blob.",
            failure.Message);
        AssertBatchProcesses(0, repository);
        await Assert.ThrowsAsync<GitSourceException>(() => blobs.ReadBlobAsync(file, 12, CancellationToken.None));
    }

    [Fact]
    public async Task Blob_batch_cancellation_stops_git()
    {
        var repository = CreateRepository();
        Write(repository, "file.md", "content");
        Commit(repository, "blob");
        await using var blobs = BlobBatch(repository);
        await blobs.ReadBlobAsync(ObjectId(repository, "file.md"), 7, CancellationToken.None);
        AssertBatchProcesses(1, repository);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blobs.ReadBlobAsync(ObjectId(repository, "file.md"), 7, new CancellationToken(true)));

        AssertBatchProcesses(0, repository);
    }

    [Fact]
    public async Task A_scan_cancelled_between_blob_reads_stops_git()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["one"]));
        Write(repository, "skills/one/shared/SKILL.md", "one");
        Commit(repository, "cancelled scan");
        var mirror = Path.Combine(_root, "cancelled-mirror");
        using var cancellation = new CancellationTokenSource();
        // The Node aliases are read after fleet.yml and before the Skill files: cancel there, with the batch process running.
        var nodes = new CancellingNodes(cancellation, () => BatchProcesses(mirror).Count);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GitSourceScanner(repository, mirror, nodes).ScanAsync(null, cancellation.Token));

        if (OperatingSystem.IsLinux()) Assert.Equal(1, nodes.RunningWhenCancelled);
        AssertBatchProcesses(0, mirror);
    }

    [Fact]
    public async Task A_Skill_file_over_the_size_limit_is_reported_without_being_read()
    {
        if (OperatingSystem.IsWindows()) return;
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["one"]));
        Write(repository, "skills/one/shared/SKILL.md", "one");
        Write(repository, "skills/one/shared/large.bin", System.Security.Cryptography.RandomNumberGenerator.GetBytes(4096));
        Commit(repository, "a file over the limit");
        var mirror = Path.Combine(_root, "oversized-mirror");
        var scanner = new GitSourceScanner(repository, mirror, new Nodes(_nodeId), new SourceLimits(MaxFileBytes: 1024));
        // The first scan fetches one pack, and the incompressible file is most of it. Overwrite the middle of the pack: git still
        // lists the file's size from its header, and a read of its content would fail the scan.
        await scanner.ScanAsync(null, CancellationToken.None);
        var pack = Assert.Single(Directory.EnumerateFiles(mirror, "*.pack", SearchOption.AllDirectories));
        File.SetUnixFileMode(pack, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using (var stream = new FileStream(pack, FileMode.Open, FileAccess.Write))
        {
            stream.Position = stream.Length / 2;
            stream.Write(new byte[64]);
        }

        var result = await scanner.ScanAsync(null, CancellationToken.None);

        Assert.Contains(Assert.IsType<SourceScanResult.Invalid>(result).Diagnostics, x => x.Code == "file_too_large");
    }

    [Fact]
    public async Task A_completed_scan_leaves_no_git_running()
    {
        var repository = CreateRepository();
        Write(repository, "fleet.yml", Manifest(["one"]));
        Write(repository, "skills/one/shared/SKILL.md", "one");
        Write(repository, "skills/one/shared/notes.md", "notes");
        Commit(repository, "completed scan");
        var mirror = Path.Combine(_root, "completed-mirror");

        var snapshot = Assert.IsType<SourceScanResult.Snapshot>(
            await new GitSourceScanner(repository, mirror, new Nodes(_nodeId)).ScanAsync(null, CancellationToken.None));

        Assert.Single(snapshot.Value.Targets, x => x.TargetName == "skills");
        AssertBatchProcesses(0, mirror);
    }

    private static GitBlobBatch BlobBatch(string repository) =>
        new GitProcess().StartBlobBatch(repository, ["cat-file", "--batch"], TimeSpan.FromSeconds(30));

    private static string ObjectId(string repository, string path) => Output(repository, "rev-parse", $"HEAD:{path}");

    /// <summary>Checks how many <c>git cat-file --batch</c> processes run in <paramref name="directory"/>. Only Linux has the /proc
    /// this reads; elsewhere the check is skipped and the rest of the test still runs.</summary>
    private static void AssertBatchProcesses(int expected, string directory)
    {
        if (OperatingSystem.IsLinux()) Assert.Equal(expected, BatchProcesses(directory).Count);
    }

    /// <summary>The <c>git cat-file --batch</c> processes running in <paramref name="directory"/>, read from /proc; none off Linux.</summary>
    private static List<int> BatchProcesses(string directory)
    {
        var full = Path.GetFullPath(directory);
        var found = new List<int>();
        if (!OperatingSystem.IsLinux()) return found;
        foreach (var entry in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(entry), out var pid)) continue;
            try
            {
                var command = File.ReadAllText(Path.Combine(entry, "cmdline")).Split('\0');
                if (command.Contains("cat-file") && command.Contains("--batch") && new DirectoryInfo(Path.Combine(entry, "cwd")).LinkTarget == full)
                    found.Add(pid);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    private static string Output(string repository, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repository, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    private sealed class CancellingNodes(CancellationTokenSource cancellation, Func<int> running) : IEnrolledNodeSource
    {
        public int RunningWhenCancelled { get; private set; } = -1;

        public Task<IReadOnlyDictionary<string, NodeId>> GetNodeAliasesAsync(CancellationToken cancellationToken)
        {
            RunningWhenCancelled = running();
            cancellation.Cancel();
            return Task.FromResult<IReadOnlyDictionary<string, NodeId>>(
                new Dictionary<string, NodeId>(StringComparer.Ordinal) { ["fixture"] = new(Guid.NewGuid()) });
        }
    }

    private GitSourceScanner Scanner(string repository) => new(repository, Path.Combine(_root, $"mirror-{Guid.NewGuid():N}"), new Nodes(_nodeId));

    private string CreateRepository()
    {
        var path = Path.Combine(_root, "source");
        Directory.CreateDirectory(path);
        Run(path, "init", "-b", "main");
        Run(path, "config", "user.email", "fixture@example.invalid");
        Run(path, "config", "user.name", "Fleet Fixture");
        return path;
    }

    private static string Manifest(string[] groups, string alias = "fixture")
    {
        var subscribedGroups = groups.Length == 0 ? "groups: []" : $"groups:\n{string.Join('\n', groups.Select(x => $"          - {x}"))}";
        return $$"""
        schema: fleet/v1
        targets:
          skills:
            base: home
            path: .agents/skills
        nodes:
          {{alias}}:
            targets:
              skills:
                {{subscribedGroups}}

        """;
    }

    private static void Write(string repository, string relativePath, string content) => Write(repository, relativePath, Encoding.UTF8.GetBytes(content));
    private static void Write(string repository, string relativePath, byte[] content)
    {
        var path = Path.Combine(repository, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        Run(repository, "add", relativePath);
    }

    private static void Commit(string repository, string message) => Run(repository, "commit", "-m", message);
    private static void Run(string repository, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repository, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        GC.SuppressFinalize(this);
    }

    private sealed class Nodes : IEnrolledNodeSource
    {
        private readonly IReadOnlyDictionary<string, NodeId> _nodes;

        public Nodes(NodeId id) : this(new Dictionary<string, NodeId>(StringComparer.Ordinal) { ["fixture"] = id }) { }

        public Nodes(IReadOnlyDictionary<string, NodeId> nodes) => _nodes = nodes;

        public Task<IReadOnlyDictionary<string, NodeId>> GetNodeAliasesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_nodes);
    }
}
