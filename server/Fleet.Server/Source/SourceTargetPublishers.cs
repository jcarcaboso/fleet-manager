using Fleet.Core.Coordination;

namespace Fleet.Server.Source;

internal static class SourceTargetPublishers
{
    internal static readonly SnapshotBundle EmptyAgentInstructions = AgentInstructionsBundle([]);

    private delegate IEnumerable<SnapshotTarget> TargetPublisher(TargetPublication context);

    private static readonly TargetPublisher[] Publishers =
    [
        BuildSkillTargets,
        BuildAgentTargets,
        BuildAiClientTargets,
    ];

    internal static SnapshotTarget[] Publish(TargetPublication publication) =>
        Publishers.SelectMany(publisher => publisher(publication)).ToArray();

    internal static SnapshotBundle AgentInstructionsBundle(byte[] content) =>
        new(BundleDigests.FileDigest(content), BundleDigests.FileSchema, content.LongLength, content);

    internal static IEnumerable<string> SelectedGroups(
        ManifestTarget target,
        IReadOnlyDictionary<string, Dictionary<string, BuiltSkill>> groups) =>
        target.Groups is { Count: > 0 } ? target.Groups : groups.Keys.Order(StringComparer.Ordinal);

    private static IEnumerable<SnapshotTarget> BuildSkillTargets(TargetPublication publication)
    {
        foreach (var pair in publication.Manifest.Nodes.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var target = pair.Value.Targets.Skills;
            var skills = new Dictionary<string, SnapshotSkill>(StringComparer.Ordinal);
            foreach (var group in SelectedGroups(target, publication.SkillGroups))
                foreach (var skill in publication.SkillGroups[group].OrderBy(x => x.Key, StringComparer.Ordinal))
                    skills.TryAdd(skill.Key, new SnapshotSkill(skill.Key, skill.Value.Bundle.Digest));
            var descriptor = new TargetDescriptor("home", target.Path ?? publication.Manifest.Targets.Skills.Path!);
            var claudePath = AiClientRegistry.Get("claude").Skills!.Path;
            var antigravityPath = AiClientRegistry.Get("antigravity").Skills!.Path;
            var resolvedSkills = skills.Values.ToArray();
            var excludeClaude = target.ExcludeClaude ?? publication.Manifest.Targets.Skills.ExcludeClaude ?? false;
            var excludeAntigravity = target.ExcludeAntigravity ?? publication.Manifest.Targets.Skills.ExcludeAntigravity ?? false;
            var claudeSkills = excludeClaude ? [] : resolvedSkills;
            var antigravitySkills = excludeAntigravity ? [] : resolvedSkills;
            var primarySkills = descriptor.Path == claudePath ? claudeSkills :
                descriptor.Path == antigravityPath ? antigravitySkills : resolvedSkills;
            yield return new SnapshotTarget(publication.NodeAliases[pair.Key], "skills", descriptor, primarySkills);

            if (descriptor.Path != claudePath)
                yield return new SnapshotTarget(publication.NodeAliases[pair.Key], "skills/claude",
                    new TargetDescriptor("home", claudePath), claudeSkills);

            if (descriptor.Path != antigravityPath)
                yield return new SnapshotTarget(publication.NodeAliases[pair.Key], "skills/antigravity",
                    new TargetDescriptor("home", antigravityPath), antigravitySkills);
        }
    }

    private static IEnumerable<SnapshotTarget> BuildAgentTargets(TargetPublication publication)
    {
        foreach (var node in publication.Manifest.Nodes.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var configured = node.Value.Targets.Agents;
            if (configured is null) continue;
            if (configured.Count == 0)
            {
                foreach (var client in AiClientRegistry.All.OrderBy(x => x.Id, StringComparer.Ordinal))
                    yield return new SnapshotTarget(publication.NodeAliases[node.Key], client.AgentFileTargetName,
                        new TargetDescriptor("home", client.ConfigPath), [],
                        new SnapshotFile(client.AgentFileName, EmptyAgentInstructions.Digest));
                continue;
            }
            var desiredByClient = new Dictionary<string, SnapshotBundle>(StringComparer.Ordinal);
            foreach (var agentTarget in configured)
                foreach (var client in agentTarget!.Clients ?? AiClientRegistry.All.Select(x => x.Id))
                    desiredByClient.Add(client, publication.AgentSources[agentTarget.Source!]);
            foreach (var desired in desiredByClient.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var client = AiClientRegistry.Get(desired.Key);
                yield return new SnapshotTarget(publication.NodeAliases[node.Key], client.AgentFileTargetName,
                    new TargetDescriptor("home", client.ConfigPath), [],
                    new SnapshotFile(client.AgentFileName, desired.Value.Digest));
            }
        }
    }

    private static IEnumerable<SnapshotTarget> BuildAiClientTargets(TargetPublication publication)
    {
        CliProxyRules.TryNormalizeBaseUrl(publication.Manifest.CliProxy?.BaseUrl, out var baseUrl);
        foreach (var node in publication.Manifest.Nodes.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var configuredClients = node.Value.Targets.AiClients ?? new Dictionary<string, ManifestAiClientTarget>();
            foreach (var configured in configuredClients.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var desired = configured.Value;
                var client = AiClientRegistry.Get(configured.Key);
                yield return new SnapshotTarget(publication.NodeAliases[node.Key], client.TargetName,
                    new TargetDescriptor("home", client.ConfigPath), [],
                    AiClient: new AiClientAssignment(CliProxyRules.AiClientSchema, client.Id, desired.Mode!,
                        desired.Mode == AiClientRegistry.CliProxyMode ? baseUrl : null,
                        desired.Mode == AiClientRegistry.CliProxyMode ? desired.Model : null));
            }
        }
    }
}

internal sealed record TargetPublication(
    FleetManifest Manifest,
    IReadOnlyDictionary<string, NodeId> NodeAliases,
    Dictionary<string, Dictionary<string, BuiltSkill>> SkillGroups,
    IReadOnlyDictionary<string, SnapshotBundle> AgentSources);

internal sealed record BuiltSkill(SnapshotBundle Bundle, string Location);
