using System.Text;
using Fleet.Core.Coordination;
using Microsoft.Extensions.Logging;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Fleet.Server.Source;

public sealed class GitSourceScanner(
    string remote,
    string mirrorPath,
    IEnrolledNodeSource nodes,
    SourceLimits? limits = null,
    ILogger? logger = null,
    TimeProvider? clock = null)
{
    private const int CoordinationWarningMessageChars = 2_048;
    private readonly SourceLimits _limits = limits ?? new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly GitProcess _git = new();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly StringComparer PortableComparer = StringComparer.OrdinalIgnoreCase;

    public async Task<SourceScanResult> ScanAsync(string? lastObservedRevision, CancellationToken cancellationToken)
    {
        using var scanTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        scanTimeout.CancelAfter(TimeSpan.FromSeconds(_limits.ScanTimeoutSeconds));
        var scanToken = scanTimeout.Token;
        try
        {
            ValidateLimits();
            await PrepareMirrorAsync(scanToken);
            var revision = Text(await RunGitAsync(["rev-parse", "refs/remotes/origin/main^{commit}"], scanToken));
            if (StringComparer.Ordinal.Equals(revision, lastObservedRevision))
                return new SourceScanResult.Unchanged(revision);

            // Blobs are read only past this point: a polling tick on an unchanged revision starts no cat-file process.
            await using var blobs = _git.StartBlobBatch(mirrorPath, Hardened(["cat-file", "--batch"]),
                TimeSpan.FromSeconds(_limits.GitCommandTimeoutSeconds));
            var treeOutputLimit = checked(((long)_limits.MaxEntries + 1) * (_limits.MaxPathBytes + 128L));
            var entries = ParseTree(await RunGitAsync(["ls-tree", "-lrz", "--full-tree", revision], scanToken, treeOutputLimit));
            var diagnostics = new DiagnosticBag(_limits.MaxDiagnostics);
            ValidateRepositoryEntries(entries, diagnostics);
            var manifestEntry = entries.SingleOrDefault(x => x.Path == "fleet.yml");
            if (manifestEntry is null)
            {
                diagnostics.Add("missing_manifest", "The repository root must contain fleet.yml.", "fleet.yml");
                return new SourceScanResult.Invalid(revision, diagnostics.Items);
            }
            if (manifestEntry.Type != "blob" || manifestEntry.Mode is not ("100644" or "100755"))
                return new SourceScanResult.Invalid(revision, diagnostics.Items);
            if (manifestEntry.Size > _limits.MaxManifestBytes)
            {
                diagnostics.Add("manifest_too_large", $"fleet.yml exceeds {_limits.MaxManifestBytes} bytes.", "fleet.yml");
                return new SourceScanResult.Invalid(revision, diagnostics.Items);
            }

            var manifestBytes = await ReadBlobAsync(blobs, manifestEntry!, scanToken);

            FleetManifest manifest;
            try
            {
                var yaml = StrictUtf8.GetString(manifestBytes);
                ValidateYamlEvents(yaml);
                manifest = ManifestSchemaParser.Parse(yaml);
            }
            catch (UnsupportedManifestSchemaException)
            {
                return Invalid(revision, "unsupported_schema", $"fleet.yml schema must be one of: {ManifestSchemaParser.SupportedSchemas}.", "fleet.yml");
            }
            catch (Exception exception) when (exception is YamlException or DecoderFallbackException)
            {
                return Invalid(revision, "invalid_manifest", "fleet.yml does not match its declared schema.", "fleet.yml");
            }

            // Null without nodes, so the previous reserved aliases stay in place and ValidateManifest reports missing_nodes.
            var manifestAliases = manifest.Nodes?.Keys.ToHashSet(StringComparer.Ordinal);
            var nodeAliases = (await nodes.GetNodeAliasesAsync(scanToken))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var agentSources = await BuildAgentSourcesAsync(blobs, entries, diagnostics, scanToken);
            var skillsByGroup = await BuildSkillsAsync(blobs, entries, diagnostics, scanToken);
            ValidateManifest(manifest, nodeAliases, agentSources, skillsByGroup, diagnostics);
            // The Server sends the CLIProxy key to the declared proxy, and Agents to the assigned one, so only allowed proxies may be named.
            if (CliProxyRules.TryNormalizeBaseUrl(manifest.CliProxy?.BaseUrl, out _) &&
                !CliProxyRules.IsAllowed(_limits.AllowedCliProxyBaseUrls, manifest.CliProxy?.BaseUrl))
                diagnostics.Add("cliproxy_base_url_not_allowed", "cliproxy.base-url is not in the Server's Fleet:CliProxyAllowedBaseUrls.", "fleet.yml");
            if (diagnostics.Any)
                return new SourceScanResult.Invalid(revision, diagnostics.Items, manifestAliases);

            var warnings = BuildWarnings(manifest, nodeAliases, skillsByGroup, diagnostics, scanToken);
            if (diagnostics.Any)
                return new SourceScanResult.Invalid(revision, diagnostics.Items, manifestAliases);
            var publication = new TargetPublication(manifest, nodeAliases, skillsByGroup, agentSources);
            var targets = SourceTargetPublishers.Publish(publication);
            var bundles = skillsByGroup.Values.SelectMany(x => x.Values).Select(x => x.Bundle)
                .Concat(agentSources.Values)
                .Concat(targets.Any(x => x.File?.BundleDigest == SourceTargetPublishers.EmptyAgentInstructions.Digest)
                    ? [SourceTargetPublishers.EmptyAgentInstructions]
                    : [])
                .DistinctBy(x => x.Digest, StringComparer.Ordinal).OrderBy(x => x.Digest, StringComparer.Ordinal).ToArray();
            var commit = await ReadCommitMetadataAsync(revision, scanToken);
            CliProxyRules.TryNormalizeBaseUrl(manifest.CliProxy?.BaseUrl, out var cliProxyBaseUrl);
            return new SourceScanResult.Snapshot(new AcceptedSourceSnapshot(revision, bundles, targets, warnings, _clock.GetUtcNow(), commit), cliProxyBaseUrl, manifestAliases);
        }
        catch (Exception exception) when (exception is GitSourceException or IOException or UnauthorizedAccessException or DecoderFallbackException or FormatException or OverflowException)
        {
            return Invalid(null, "git_source_failure", Bound(exception.Message));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Invalid(null, "git_source_failure", "Source scanning exceeded its time limit.");
        }
    }

    // Subject, author name and committer date of the tip commit. The format has no email, and the output is bounded: a failure,
    // a malformed answer or an oversized message gives null and never fails the scan. Only cancellation propagates.
    private async Task<CommitMetadata?> ReadCommitMetadataAsync(string revision, CancellationToken cancellationToken)
    {
        try
        {
            var output = await RunGitAsync(["show", "-s", "--no-show-signature", "--encoding=UTF-8", "--format=%s%x00%an%x00%cI", revision],
                cancellationToken, 64 * 1024);
            var fields = new UTF8Encoding(false, false).GetString(output).TrimEnd('\n').Split('\0');
            if (fields.Length != 3) return null;
            DateTimeOffset? committedAt = DateTimeOffset.TryParse(fields[2], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed) ? parsed.ToUniversalTime() : null;
            return CommitMetadataRules.Sanitize(new CommitMetadata(fields[0], fields[1], committedAt));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is GitSourceException or IOException or UnauthorizedAccessException or FormatException)
        {
            // The message of a Git failure may contain remote text, so only its type is logged.
            logger?.LogWarning("Commit metadata could not be read: {ErrorType}", exception.GetType().Name);
            return null;
        }
    }

    private async Task<Dictionary<string, SnapshotBundle>> BuildAgentSourcesAsync(
        GitBlobBatch blobs, IReadOnlyList<TreeEntry> entries, DiagnosticBag diagnostics, CancellationToken cancellationToken)
    {
        var agentEntries = entries.Where(x => x.Path.StartsWith("agents/", StringComparison.Ordinal)).ToArray();
        foreach (var rootFile in agentEntries.Where(x => !x.Path["agents/".Length..].Contains('/')))
            diagnostics.Add("unexpected_agent_file", "Agent instruction files must be stored as agents/<source>/AGENTS.md.", rootFile.Path);

        var sourceNames = agentEntries
            .Select(x => x.Path["agents/".Length..].Split('/'))
            .Where(x => x.Length > 1)
            .Select(x => x[0])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        var sources = new Dictionary<string, SnapshotBundle>(StringComparer.Ordinal);
        foreach (var source in sourceNames)
        {
            var sourcePath = $"agents/{source}";
            var expectedPath = $"{sourcePath}/AGENTS.md";
            ValidateName(source, "agent_source", sourcePath, diagnostics);
            var sourceEntries = agentEntries.Where(x => x.Path.StartsWith(sourcePath + '/', StringComparison.Ordinal)).ToArray();
            foreach (var unexpected in sourceEntries.Where(x => x.Path != expectedPath))
                diagnostics.Add("unexpected_agent_file", "An agent source directory may contain only AGENTS.md.", unexpected.Path);
            var entry = sourceEntries.SingleOrDefault(x => x.Path == expectedPath);
            if (entry is null || entry.Type != "blob" || entry.Mode is not ("100644" or "100755"))
            {
                diagnostics.Add("missing_agent_instructions", "An agent source directory must contain AGENTS.md.", expectedPath);
                continue;
            }
            var bundle = await BuildAgentInstructionsFileAsync(blobs, entry, diagnostics, cancellationToken);
            if (bundle is not null) sources.Add(source, bundle);
        }
        return sources;
    }

    private async Task<SnapshotBundle?> BuildAgentInstructionsFileAsync(
        GitBlobBatch blobs, TreeEntry entry, DiagnosticBag diagnostics, CancellationToken cancellationToken)
    {
        if (entry.Size > _limits.MaxAgentInstructionsBytes)
        {
            diagnostics.Add("agent_instructions_too_large",
                $"{entry.Path} exceeds {_limits.MaxAgentInstructionsBytes} bytes.", entry.Path);
            return null;
        }
        var content = await ReadBlobAsync(blobs, entry, cancellationToken);
        return SourceTargetPublishers.AgentInstructionsBundle(content);
    }

    private async Task PrepareMirrorAsync(CancellationToken cancellationToken)
    {
        ValidateRemote(remote);
        EnsurePrivateMirrorDirectory(mirrorPath);
        var marker = Path.Combine(mirrorPath, ".fleet-source-mirror-v1");
        if (!File.Exists(marker))
        {
            if (Directory.EnumerateFileSystemEntries(mirrorPath).Any())
                throw new GitSourceException("The source mirror directory was not created by Fleet.");
            await RunGitAsync(["init", "--bare"], cancellationToken);
            File.WriteAllText(marker, "fleet-source-mirror-v1\n", Encoding.ASCII);
        }
        ValidateMirrorTree(cancellationToken);
        if (!Text(await RunGitAsync(["rev-parse", "--is-bare-repository"], cancellationToken)).Equals("true", StringComparison.Ordinal))
            throw new GitSourceException("The source mirror is not a bare Git repository.");
        WriteControlledRepositoryConfig();
        await RunGitAsync(["fetch", "--force", "--depth=1", "--no-tags", "--prune", "--no-recurse-submodules",
            "--no-auto-maintenance", "--no-write-fetch-head", "--upload-pack=git-upload-pack", "--", remote,
            "+refs/heads/main:refs/remotes/origin/main"],
            cancellationToken, 1024 * 1024);
        ValidateMirrorTree(cancellationToken);
    }

    private async Task<Dictionary<string, Dictionary<string, BuiltSkill>>> BuildSkillsAsync(
        GitBlobBatch blobs, IReadOnlyList<TreeEntry> entries, DiagnosticBag diagnostics, CancellationToken cancellationToken)
    {
        foreach (var legacy in entries.Where(x => x.Path.StartsWith("groups/", StringComparison.Ordinal)))
            diagnostics.Add("legacy_skill_layout", "Skill groups must be stored below skills/.", legacy.Path);
        var skillEntries = entries.Where(x => x.Path.StartsWith("skills/", StringComparison.Ordinal)).ToArray();
        foreach (var shallow in skillEntries.Where(x => x.Path["skills/".Length..].Split('/').Length < 3))
            diagnostics.Add("unexpected_skill_file", "Skill files must be stored as skills/<group>/<skill>/<path>.", shallow.Path);
        var groups = skillEntries
            .Select(x => x.Path["skills/".Length..].Split('/'))
            .Where(x => x.Length >= 3)
            .Select(x => x[0])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        var result = new Dictionary<string, Dictionary<string, BuiltSkill>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var prefix = $"skills/{group}/";
            ValidateName(group, "group", prefix.TrimEnd('/'), diagnostics);
            var groupEntries = skillEntries.Where(x => x.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            var skillNames = groupEntries.Select(x => x.Path[prefix.Length..].Split('/'))
                .Where(x => x.Length > 1).Select(x => x[0])
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var built = new Dictionary<string, BuiltSkill>(StringComparer.Ordinal);
            foreach (var skill in skillNames)
            {
                var skillPrefix = $"{prefix}{skill}/";
                var source = groupEntries.Where(x => x.Path.StartsWith(skillPrefix, StringComparison.Ordinal)).ToArray();
                ValidateName(skill, "skill", skillPrefix, diagnostics);
                if (!source.Any(x => x.Path == skillPrefix + "SKILL.md" && x.Type == "blob" && x.Mode != "120000"))
                    diagnostics.Add("missing_skill_manifest", "A Skill root must contain SKILL.md.", skillPrefix + "SKILL.md");
                var files = new List<SourceFile>(source.Length);
                var seen = new HashSet<string>(PortableComparer);
                foreach (var entry in source)
                {
                    var relative = entry.Path[skillPrefix.Length..].Normalize(NormalizationForm.FormC);
                    if (!seen.Add(relative)) diagnostics.Add("path_collision", "Paths collide after case folding or Unicode normalization.", entry.Path);
                    if (entry.Type != "blob" || entry.Mode == "120000") continue;
                    // A scan with a diagnostic publishes nothing, so it reads no more file content. That also keeps a file over the
                    // size limits, which ValidateRepositoryEntries has reported by now, out of memory.
                    if (diagnostics.Any) continue;
                    files.Add(new SourceFile(relative, await ReadBlobAsync(blobs, entry, cancellationToken), entry.Mode == "100755"));
                }
                if (!diagnostics.Any)
                {
                    var encodedSize = BundleEncoder.EncodedSize(files);
                    if (encodedSize > _limits.MaxBundleBytes)
                        diagnostics.Add("bundle_too_large", $"Encoded Bundle exceeds {_limits.MaxBundleBytes} bytes.", skillPrefix.TrimEnd('/'));
                    else
                        built.Add(skill, new BuiltSkill(BundleEncoder.Encode(skill, files), skillPrefix.TrimEnd('/')));
                }
            }
            result[group] = built;
        }
        return result;
    }

    private void ValidateRepositoryEntries(IReadOnlyList<TreeEntry> entries, DiagnosticBag diagnostics)
    {
        if (entries.Count > _limits.MaxEntries) diagnostics.Add("too_many_entries", $"Repository has more than {_limits.MaxEntries} entries.");
        long total = 0;
        var seen = new Dictionary<string, (string Original, bool IsFile)>(PortableComparer);
        foreach (var entry in entries)
        {
            string normalized;
            try { normalized = entry.Path.Normalize(NormalizationForm.FormC); }
            catch (ArgumentException) { diagnostics.Add("invalid_path", "Path contains invalid Unicode.", entry.Path); continue; }
            var segments = normalized.Split('/');
            if (normalized.StartsWith('/') || segments.Any(x => x is "" or "." or "..") || normalized.Contains('\\') || HasControlCharacter(normalized))
                diagnostics.Add("unsafe_path", "Path must be a safe relative slash-separated path without control characters.", entry.Path);
            if (StrictUtf8.GetByteCount(normalized) > _limits.MaxPathBytes) diagnostics.Add("path_too_long", "Path exceeds the byte limit.", entry.Path);
            if (segments.Length > _limits.MaxTreeDepth) diagnostics.Add("tree_too_deep", "Path exceeds the tree depth limit.", entry.Path);
            var prefix = "";
            for (var index = 0; index < segments.Length; index++)
            {
                prefix = index == 0 ? segments[index] : $"{prefix}/{segments[index]}";
                var isFile = index == segments.Length - 1;
                if (seen.TryGetValue(prefix, out var prior) && (prior.Original != prefix || prior.IsFile != isFile))
                    diagnostics.Add("path_collision", "Paths or directory prefixes collide after case folding or Unicode normalization.", entry.Path);
                else
                    seen.TryAdd(prefix, (prefix, isFile));
            }
            if (entry.Type != "blob" || entry.Mode is not ("100644" or "100755")) diagnostics.Add("unsafe_entry_type", "Only regular files are accepted.", entry.Path);
            if (entry.Size > _limits.MaxFileBytes) diagnostics.Add("file_too_large", "File exceeds the size limit.", entry.Path);
            total = checked(total + entry.Size);
        }
        if (total > _limits.MaxTotalBytes) diagnostics.Add("source_too_large", "Repository file bytes exceed the total size limit.");
    }

    private static void ValidateManifest(
        FleetManifest manifest,
        IReadOnlyDictionary<string, NodeId> nodeAliases,
        IReadOnlyDictionary<string, SnapshotBundle> agentSources,
        IReadOnlyDictionary<string, Dictionary<string, BuiltSkill>> skillGroups,
        DiagnosticBag diagnostics)
    {
        if (manifest is null) { diagnostics.Add("invalid_manifest", "fleet.yml must contain a mapping."); return; }
        var defaultTarget = manifest.Targets?.Skills;
        ValidateTarget(defaultTarget?.Base, defaultTarget?.Path, diagnostics);
        if (manifest.Nodes is null) { diagnostics.Add("missing_nodes", "nodes is required.", "fleet.yml"); return; }
        if (manifest.Nodes.Count > 10_000) { diagnostics.Add("too_many_nodes", "nodes contains more than 10000 entries.", "fleet.yml"); return; }
        foreach (var (alias, node) in manifest.Nodes)
        {
            if (!nodeAliases.ContainsKey(alias)) diagnostics.Add("unknown_node", $"Node alias '{alias}' is not enrolled.", "fleet.yml");
            var target = node?.Targets?.Skills;
            if (target is null) { diagnostics.Add("missing_node_target", $"Node '{alias}' must configure the skills Target.", "fleet.yml"); continue; }
            ValidateTarget(defaultTarget?.Base, target.Path ?? defaultTarget?.Path, diagnostics);
            var seenGroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in target.Groups ?? [])
            {
                ValidateName(group, "group", "fleet.yml", diagnostics);
                if (string.IsNullOrEmpty(group)) continue;
                if (!skillGroups.ContainsKey(group))
                    diagnostics.Add("unknown_group", $"Node '{alias}' selects unknown group '{group}'.", "fleet.yml");
                if (!seenGroups.Add(group))
                    diagnostics.Add("duplicate_group", $"Node '{alias}' selects group '{group}' more than once.", "fleet.yml");
            }
            if (node!.Targets.Agents is not null)
            {
                var assignedClients = new HashSet<string>(StringComparer.Ordinal);
                foreach (var agentTarget in node.Targets.Agents)
                {
                    if (agentTarget is null)
                    {
                        diagnostics.Add("invalid_agent_target", $"Node '{alias}' contains an empty agent Target.", "fleet.yml");
                        continue;
                    }
                    ValidateName(agentTarget.Source, "agent_source", "fleet.yml", diagnostics);
                    if (agentTarget.Source is not null && !agentSources.ContainsKey(agentTarget.Source))
                        diagnostics.Add("unknown_agent_source", $"Node '{alias}' refers to unknown agent source '{agentTarget.Source}'.", "fleet.yml");
                    if (agentTarget.Clients is { Count: 0 })
                        diagnostics.Add("empty_agent_clients", $"Node '{alias}' contains an agent Target with an empty clients list.", "fleet.yml");
                    foreach (var client in agentTarget.Clients ?? AiClientRegistry.All.Select(x => x.Id))
                    {
                        if (AiClientRegistry.Find(client) is null)
                        {
                            diagnostics.Add("unknown_agent_client", $"Node '{alias}' configures unknown agent client '{client}'.", "fleet.yml");
                            continue;
                        }
                        if (!assignedClients.Add(client))
                            diagnostics.Add("duplicate_agent_client", $"Node '{alias}' assigns agent client '{client}' more than once.", "fleet.yml");
                    }
                }
            }
            if (node.Targets.AiClients is not null)
            {
                foreach (var (client, aiTarget) in node.Targets.AiClients)
                {
                    if (AiClientRegistry.Find(client) is not { } descriptor)
                    {
                        diagnostics.Add("unknown_ai_client", $"Node '{alias}' configures unknown AI client '{client}'.", "fleet.yml");
                        continue;
                    }
                    if (aiTarget?.Mode is not { } mode || !descriptor.Modes.Contains(mode))
                    {
                        diagnostics.Add("invalid_ai_client_mode",
                            $"Node '{alias}' AI client '{client}' mode must be {string.Join(" or ", descriptor.Modes)}.", "fleet.yml");
                        continue;
                    }
                    if (aiTarget.Mode == "native" && aiTarget.Model is not null)
                        diagnostics.Add("invalid_ai_client_model", $"Node '{alias}' native AI client '{client}' must not configure a model.", "fleet.yml");
                    if (aiTarget.Mode == "cliproxy" && aiTarget.Model is not null && !CliProxyRules.IsValidModelId(aiTarget.Model))
                        diagnostics.Add("invalid_ai_client_model", $"Node '{alias}' AI client '{client}' has an invalid model.", "fleet.yml");
                }
            }
        }
        var usesCliProxy = manifest.Nodes.Values.Any(node => node?.Targets?.AiClients?.Values.Any(target => target?.Mode == "cliproxy") == true);
        if (usesCliProxy && !CliProxyRules.TryNormalizeBaseUrl(manifest.CliProxy?.BaseUrl, out _))
            diagnostics.Add("invalid_cliproxy_base_url", "cliproxy.base-url must be an HTTPS origin or its /v1 endpoint, without credentials, query, or fragment.", "fleet.yml");
    }

    private static void ValidateTarget(string? @base, string? path, DiagnosticBag diagnostics)
    {
        if (@base != "home") diagnostics.Add("invalid_target_base", "The skills Target base must be home.", "fleet.yml");
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains('\\') || path.Split('/').Any(x => x is "" or "." or "..")
            || HasControlCharacter(path))
            diagnostics.Add("invalid_target_path", "The skills Target path must be a non-empty safe relative path without control characters.", "fleet.yml");
    }

    /// <summary>
    /// C0, DEL and C1 control characters and the Unicode line and paragraph separators. A YAML block
    /// scalar such as <c>path: |</c> ends in a newline; such paths are rejected, never trimmed.
    /// </summary>
    private static bool HasControlCharacter(string value) => value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    private static void ValidateName(string? name, string kind, string path, DiagnosticBag diagnostics)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 63 || name.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) || name[0] == '-' || name[^1] == '-')
            diagnostics.Add($"invalid_{kind}_name", $"{kind} names must use lowercase letters, numbers, and interior hyphens.", path);
    }

    private IReadOnlyList<SourceWarning> BuildWarnings(FleetManifest manifest, IReadOnlyDictionary<string, NodeId> nodeAliases,
        Dictionary<string, Dictionary<string, BuiltSkill>> groups, DiagnosticBag diagnostics, CancellationToken cancellationToken)
    {
        var locations = groups.SelectMany(g => g.Value.Select(s => (s.Key, s.Value.Location))).GroupBy(x => x.Key, StringComparer.Ordinal)
            .Where(x => x.Skip(1).Any()).ToDictionary(x => x.Key,
                x => (IReadOnlyList<string>)x.Select(v => v.Location).Take(_limits.MaxWarningLocations + 1).ToArray(), StringComparer.Ordinal);
        var warnings = new List<SourceWarning>();
        var aggregateBytes = 0;
        foreach (var duplicate in locations.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (warnings.Count >= _limits.MaxWarnings)
            {
                diagnostics.Add("too_many_warnings", $"Source produces more than {_limits.MaxWarnings} warnings.");
                break;
            }
            var winners = manifest.Nodes
                .Select(node =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (Id: nodeAliases[node.Key].Value.ToString(), Groups: SourceTargetPublishers.SelectedGroups(node.Value.Targets.Skills, groups).Where(g => groups[g].ContainsKey(duplicate.Key)).ToArray());
                })
                .Where(x => x.Groups.Length > 1)
                .OrderBy(x => x.Id, StringComparer.Ordinal)
                .Select(x => $"{x.Id}={groups[x.Groups[0]][duplicate.Key].Location}")
                .Take(_limits.MaxWarningWinners + 1)
                .ToArray();
            if (duplicate.Value.Count > _limits.MaxWarningLocations || winners.Length > _limits.MaxWarningWinners)
            {
                diagnostics.Add("warning_too_large", $"Duplicate Skill warning for '{duplicate.Key}' exceeds its location or Node limit.");
                continue;
            }
            if (winners.Length > 0)
            {
                var message = $"Skill '{duplicate.Key}' occurs in multiple subscribed groups. Winners by Node are {string.Join(", ", winners)}.";
                if (message.Length > _limits.MaxWarningMessageChars)
                {
                    diagnostics.Add("warning_too_large", $"Duplicate Skill warning for '{duplicate.Key}' exceeds {_limits.MaxWarningMessageChars} characters.");
                    continue;
                }
                aggregateBytes = checked(aggregateBytes + StrictUtf8.GetByteCount(message) + duplicate.Value.Sum(x => StrictUtf8.GetByteCount(x)));
                if (aggregateBytes > _limits.MaxWarningBytes)
                {
                    diagnostics.Add("warnings_too_large", $"Source warnings exceed {_limits.MaxWarningBytes} UTF-8 bytes.");
                    break;
                }
                warnings.Add(new SourceWarning("duplicate_skill_name", message, duplicate.Value));
            }
        }
        // Added last and only when it fits, so it never makes an otherwise valid source invalid.
        if (RefusedSkillsPathWarning(manifest, nodeAliases) is { } refused && warnings.Count < _limits.MaxWarnings
            && aggregateBytes + StrictUtf8.GetByteCount(refused.Message) + StrictUtf8.GetByteCount(refused.SourceLocations[0]) <= _limits.MaxWarningBytes)
            warnings.Add(refused);
        return warnings;
    }

    /// <summary>
    /// Locations below home where Agents refuse the shared Skills Target. A copy of
    /// <c>PROTECTED</c> in <c>clients/bins/fleet-agent/src/actions/targets.rs</c>, which is the
    /// source of truth; keep the two in step.
    /// </summary>
    private static readonly string[] AgentProtectedSkillsLocations =
    [
        ".ssh", ".gnupg", ".config/containers", ".config/systemd", ".config/autostart", ".config/environment.d",
        ".config/fish", ".config/nvim", ".config/vim", ".local/bin", ".local/share/nvim", ".local/share/systemd",
        ".local/state/fleet-agent", "Library/LaunchAgents", "Library/LaunchDaemons", "bin", ".vim", ".bashrc",
        ".bashrc.d", ".bash_profile", ".bash_login", ".bash_logout", ".cshrc", ".tcshrc", ".kshrc", ".profile",
        ".zshrc", ".zshenv", ".zprofile", ".zlogin", ".zlogout", ".pam_environment", ".xprofile", ".xsessionrc",
    ];

    /// <summary>
    /// Whether Agents refuse <paramref name="path"/>, already a safe relative path, as the shared
    /// Skills Target: its last name is not exactly <c>skills</c>, it is not ASCII, or it is at, under
    /// or above a protected location, compared without regard to case.
    /// </summary>
    private static bool AgentRefusesSkillsPath(string path)
    {
        var target = path.Split('/');
        if (target[^1] != "skills" || !Ascii.IsValid(path)) return true;
        return AgentProtectedSkillsLocations.Select(location => location.Split('/')).Any(location =>
        {
            var shared = Math.Min(location.Length, target.Length);
            return location.Take(shared).SequenceEqual(target.Take(shared), StringComparer.OrdinalIgnoreCase);
        });
    }

    /// <summary>
    /// A warning, not an error: publication still works with Agents that accept the path, but
    /// upgraded Agents report the Target as <c>invalid_assignment</c>.
    /// </summary>
    private SourceWarning? RefusedSkillsPathWarning(FleetManifest manifest, IReadOnlyDictionary<string, NodeId> nodeAliases)
    {
        var refused = manifest.Nodes
            .Select(node => (Alias: node.Key, Id: nodeAliases[node.Key].Value.ToString(), Path: node.Value.Targets.Skills.Path ?? manifest.Targets.Skills.Path!))
            .Where(x => AgentRefusesSkillsPath(x.Path))
            .OrderBy(x => x.Id, StringComparer.Ordinal)
            .ToArray();
        if (refused.Length == 0) return null;
        const int listed = 10;
        var nodes = string.Join(", ", refused.Take(listed).Select(x => $"{x.Alias} ({x.Id})={x.Path}"));
        var more = refused.Length > listed ? $" and {refused.Length - listed} more" : "";
        var message = $"Agents refuse the skills Target path for {refused.Length} Node(s): {nodes}{more}. "
            + "The path must end in a directory named skills, use only ASCII names, and not be at, under or above a protected location. "
            + "To move an installed Target, delete the Node's fleet.yml entry, rescan, remove the Node, enroll the machine again, then add it back with an accepted path.";
        var max = _limits.MaxWarningMessageChars;
        if (message.Length > max)
            message = message[..(char.IsHighSurrogate(message[max - 1]) ? max - 1 : max)];
        return new SourceWarning("refused_skills_path", message, ["fleet.yml"]);
    }

    // The tree entry's size bounds the read. Each caller has checked that size against its limit: fleet.yml and Agent instructions
    // directly, and Skill files because BuildSkillsAsync reads nothing once ValidateRepositoryEntries has reported a file or a
    // total over the limits.
    private static Task<byte[]> ReadBlobAsync(GitBlobBatch blobs, TreeEntry entry, CancellationToken cancellationToken)
        => blobs.ReadBlobAsync(entry.ObjectId, entry.Size, cancellationToken);

    private Task<byte[]> RunGitAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, long maxOutputBytes = 16 * 1024 * 1024)
        => _git.RunAsync(mirrorPath, Hardened(arguments), cancellationToken, maxOutputBytes,
            TimeSpan.FromSeconds(_limits.GitCommandTimeoutSeconds));

    private static string[] Hardened(IReadOnlyList<string> arguments) =>
        [
            "-c", "protocol.allow=never",
            "-c", "protocol.https.allow=always",
            "-c", "protocol.ssh.allow=always",
            "-c", "protocol.file.allow=always",
            "-c", "protocol.ext.allow=never",
            "-c", "http.followRedirects=false",
            "-c", "fetch.recurseSubmodules=false",
            "-c", "submodule.recurse=false",
            "-c", "core.hooksPath=/dev/null",
            "-c", "credential.helper=",
            "-c", "credential.interactive=never",
            "-c", "fetch.fsckObjects=true",
            "-c", "gc.auto=0",
            .. arguments,
        ];

    private void ValidateMirrorTree(CancellationToken cancellationToken)
    {
        long size = 0;
        var count = 0;
        if (File.Exists(Path.Combine(mirrorPath, "objects", "info", "alternates")))
            throw new GitSourceException("The source mirror must not use an alternate object store.");
        foreach (var path in Directory.EnumerateFileSystemEntries(mirrorPath, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > _limits.MaxMirrorEntries)
                throw new GitSourceException("The source mirror exceeds its entry limit.");
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                throw new GitSourceException("The source mirror must not contain symbolic links.");
            if ((info.Attributes & FileAttributes.Directory) == 0)
                size = checked(size + info.Length);
            if (size > _limits.MaxMirrorBytes)
                throw new GitSourceException("The source mirror exceeds its on-disk byte limit.");
        }
    }

    private static void EnsurePrivateMirrorDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            throw new GitSourceException("The source mirror requires Unix directory permissions.");
        var fullPath = Path.GetFullPath(path);
        for (var current = new DirectoryInfo(fullPath); current is not null; current = current.Parent)
            if (current.Exists && ((current.Attributes & FileAttributes.ReparsePoint) != 0 || current.LinkTarget is not null))
                throw new GitSourceException("The source mirror path must not contain symbolic links.");
        if (File.Exists(fullPath) && !Directory.Exists(fullPath))
            throw new GitSourceException("The source mirror path must be a directory.");
        var info = new DirectoryInfo(fullPath);
        if (info.Exists && ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null))
            throw new GitSourceException("The source mirror path must not be a symbolic link.");
        Directory.CreateDirectory(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.GetUnixFileMode(fullPath) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw new GitSourceException("The source mirror directory must allow access only to the service account.");
    }

    private void WriteControlledRepositoryConfig()
    {
        var config = Path.Combine(mirrorPath, "config");
        var info = new FileInfo(config);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
            throw new GitSourceException("The source mirror configuration must not be a symbolic link.");
        File.WriteAllText(config, "[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n\tbare = true\n\tlogallrefupdates = false\n\tsharedrepository = 0\n", Encoding.ASCII);
    }

    private void ValidateLimits()
    {
        if (_limits.MaxEntries <= 0 || _limits.MaxTreeDepth <= 0 || _limits.MaxPathBytes <= 0 ||
            _limits.MaxFileBytes <= 0 || _limits.MaxTotalBytes <= 0 || _limits.MaxBundleBytes <= 0 ||
            _limits.MaxMirrorBytes <= 0 || _limits.MaxMirrorEntries <= 0 || _limits.MaxManifestBytes <= 0 || _limits.MaxDiagnostics <= 0 ||
            _limits.MaxWarnings <= 0 || _limits.MaxWarningWinners <= 0 || _limits.MaxWarningLocations <= 0 ||
            _limits.MaxWarningBytes <= 0 || _limits.MaxWarningMessageChars is <= 0 or > CoordinationWarningMessageChars ||
            _limits.MaxAgentInstructionsBytes <= 0 || _limits.ScanTimeoutSeconds <= 0 || _limits.GitCommandTimeoutSeconds <= 0)
            throw new GitSourceException("Source limits must be positive.");
    }

    private static void ValidateRemote(string value)
    {
        if (Path.IsPathFullyQualified(value)) return;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "ssh" or "file")
        {
            if (uri.Scheme == "https" && !string.IsNullOrEmpty(uri.UserInfo))
                throw new GitSourceException("HTTPS source remotes must not contain credentials.");
            return;
        }
        if (value.IndexOf(':') > 0 && !value.Contains("://", StringComparison.Ordinal) && !value.StartsWith('-')) return;
        throw new GitSourceException("The source remote must use HTTPS, SSH, or an absolute local file path.");
    }

    private static void ValidateYamlEvents(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        var depth = 0;
        var events = 0;
        while (parser.MoveNext())
        {
            if (++events > 10_000) throw new YamlException("YAML contains too many parsing events.");
            if (parser.Current is AnchorAlias)
                throw new YamlException("YAML aliases are not accepted.");
            if (parser.Current is MappingStart or SequenceStart)
            {
                if (++depth > 32) throw new YamlException("YAML nesting is too deep.");
            }
            else if (parser.Current is MappingEnd or SequenceEnd)
            {
                depth--;
            }
        }
    }

    private IReadOnlyList<TreeEntry> ParseTree(byte[] bytes)
    {
        var result = new List<TreeEntry>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var start = 0;
        while (start < bytes.Length)
        {
            if (result.Count > _limits.MaxEntries)
                throw new GitSourceException("git ls-tree returned too many entries.");
            var end = Array.IndexOf(bytes, (byte)0, start);
            if (end < 0) throw new GitSourceException("git ls-tree returned an unterminated entry.");
            var record = StrictUtf8.GetString(bytes, start, end - start);
            var tab = record.IndexOf('\t');
            if (tab < 0) throw new GitSourceException("git ls-tree returned a malformed entry.");
            var metadata = record[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (metadata.Length != 4) throw new GitSourceException("git ls-tree returned malformed metadata.");
            if (metadata[2].Length is not (40 or 64) || !metadata[2].All(Uri.IsHexDigit))
                throw new GitSourceException("git ls-tree returned an invalid object identifier.");
            if (metadata[1] == "blob" && metadata[3] == "-")
                throw new GitSourceException("git ls-tree omitted a blob size.");
            var size = metadata[3] == "-" ? 0 : long.TryParse(metadata[3], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new GitSourceException("git ls-tree returned an invalid size.");
            var path = record[(tab + 1)..];
            if (!paths.Add(path)) throw new GitSourceException("git ls-tree returned a duplicate path.");
            result.Add(new TreeEntry(metadata[0], metadata[1], metadata[2], size, path));
            start = end + 1;
        }
        return result;
    }

    private static string Text(byte[] bytes) => StrictUtf8.GetString(bytes).Trim();
    private static string Bound(string value) => value.Length <= 512 ? value : value[..512];
    private static SourceScanResult.Invalid Invalid(string? revision, string code, string message, string? path = null) => new(revision, [new(code, message, path)]);
    private sealed record TreeEntry(string Mode, string Type, string ObjectId, long Size, string Path);
    private sealed class DiagnosticBag(int max)
    {
        private readonly List<SourceDiagnostic> _items = [];
        public IReadOnlyList<SourceDiagnostic> Items => _items;
        public bool Any => _items.Count > 0;
        public void Add(string code, string message, string? path = null)
        {
            if (_items.Count < max) _items.Add(new(BoundUtf8(code, 100), BoundUtf8(message, 1024), path is null ? null : BoundUtf8(path, 1024)));
        }

        private static string BoundUtf8(string value, int maxBytes)
        {
            if (StrictUtf8.GetByteCount(value) <= maxBytes) return value;
            var result = new StringBuilder();
            var bytes = 0;
            foreach (var rune in value.EnumerateRunes())
            {
                var count = rune.Utf8SequenceLength;
                if (bytes + count > maxBytes) break;
                result.Append(rune.ToString());
                bytes += count;
            }
            return result.ToString();
        }
    }
}
