using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fleet.Core.Coordination;
using Fleet.Server.Persistence;
using Fleet.Server.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fleet.Server.CliProxy;

public sealed record CliProxyModel(string Id, IReadOnlyList<string> ReasoningLevels,
    long? ContextWindow = null, long? MaxContextWindow = null, long? AutoCompactTokenLimit = null);

// The body of GET cliproxy/status. The JSON names are fixed so the shape is the same under any serializer options.
public sealed record CliProxyStatus(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("intervalSeconds")] int IntervalSeconds,
    [property: JsonPropertyName("errorCode")] string? ErrorCode,
    [property: JsonPropertyName("catalogs")] IReadOnlyList<CliProxyCatalogStatus> Catalogs);

public sealed record CliProxyCatalogStatus(
    [property: JsonPropertyName("baseUrl")] string BaseUrl,
    [property: JsonPropertyName("modelCount")] int ModelCount,
    [property: JsonPropertyName("lastSuccess")] DateTimeOffset? LastSuccess,
    [property: JsonPropertyName("nextRefresh")] DateTimeOffset NextRefresh,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("errorCode")] string? ErrorCode);

public sealed class CliProxyCatalog(IHttpClientFactory clients, IOptions<FleetOptions> options, TimeProvider clock)
{
    private const int MaximumBytes = 4 * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1);
    private sealed record Entry(IReadOnlyList<CliProxyModel>? Models, DateTimeOffset? LastSuccess,
        DateTimeOffset NextRefresh, string Outcome, string? ErrorCode, DateTimeOffset? FailureSince = null);
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    // Agent reads never contact the upstream API or wait for an in-progress refresh.
    public Task<IReadOnlyList<CliProxyModel>?> GetAsync(string baseUrl, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(options.Value.CliProxyApiKey.Length > 0 && entries.TryGetValue(baseUrl, out var entry)
            ? entry.Models : null);
    }

    public IReadOnlyList<string> BaseUrls() => entries.Keys.Order(StringComparer.Ordinal).ToArray();

    // Stable throughout one outage, cleared by recovery. A later outage must not inherit its acknowledgement.
    public DateTimeOffset? FailureSince(string baseUrl) => entries.TryGetValue(baseUrl, out var entry) ? entry.FailureSince : null;

    public CliProxyStatus Status() => new(
        options.Value.CliProxyApiKey.Length > 0,
        options.Value.CliProxySyncIntervalSeconds,
        options.Value.CliProxyApiKey.Length == 0 ? "credential_unavailable" : null,
        entries.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new CliProxyCatalogStatus(
            pair.Key,
            pair.Value.Models?.Count ?? 0,
            pair.Value.LastSuccess,
            pair.Value.NextRefresh,
            pair.Value.Outcome,
            pair.Value.ErrorCode)).ToArray());

    /// <summary>The distinct CLIProxy base URLs of current AI client Assignments of the Workspace's Nodes that are not revoked.</summary>
    public static Task<string[]> AssignedBaseUrlsAsync(FleetDbContext db, Guid workspaceId, CancellationToken ct) =>
        (from assignment in db.Assignments.AsNoTracking()
         join client in db.AssignmentAiClients on assignment.Id equals client.AssignmentId
         join node in db.Nodes on assignment.NodeId equals node.Id
         where assignment.IsCurrent && client.Mode == "cliproxy" && client.BaseUrl != null &&
               node.WorkspaceId == workspaceId && node.RevokedAt == null
         select client.BaseUrl!).Distinct().ToArrayAsync(ct);

    public async Task SyncAsync(IEnumerable<string> baseUrls, bool force, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            // The key goes only to allowed proxies, also for Assignments published before the allowlist was set.
            var allowlist = options.Value.CliProxyAllowlist();
            var active = options.Value.CliProxyApiKey.Length == 0 ? [] : baseUrls
                .Where(url => CliProxyRules.TryNormalizeBaseUrl(url, out var normalized) && normalized == url && CliProxyRules.IsAllowed(allowlist, url))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var url in entries.Keys.Where(url => !active.Contains(url)))
                entries.TryRemove(url, out _);
            foreach (var baseUrl in active)
            {
                entries.TryGetValue(baseUrl, out var previous);
                if (!force && previous is not null && clock.GetUtcNow() < previous.NextRefresh) continue;
                var next = new Entry(previous?.Models, previous?.LastSuccess, clock.GetUtcNow().AddMinutes(1), "failed", null);
                try
                {
                    // CLIProxy's Codex response includes reasoning and context metadata omitted from the ordinary list.
                    using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models?client_version=0.154.0");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.CliProxyApiKey);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    using var response = await clients.CreateClient("cliproxy").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > MaximumBytes) throw new InvalidDataException("Oversized CLIProxy catalog.");
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var bytes = new MemoryStream();
                    var buffer = new byte[8192];
                    int count;
                    while ((count = await stream.ReadAsync(buffer, timeout.Token)) != 0)
                    {
                        if (bytes.Length + count > MaximumBytes) throw new InvalidDataException("Oversized CLIProxy catalog.");
                        bytes.Write(buffer, 0, count);
                    }
                    next = new Entry(Parse(bytes.ToArray()), clock.GetUtcNow(),
                        clock.GetUtcNow().AddSeconds(options.Value.CliProxySyncIntervalSeconds), "succeeded", null);
                }
                catch (Exception error) when (error is HttpRequestException or JsonException or IOException or InvalidDataException ||
                                             error is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    // Keep the last valid catalog during an upstream outage; never expose credentials or bodies.
                    next = next with
                    {
                        FailureSince = previous?.FailureSince ?? clock.GetUtcNow(),
                        ErrorCode = error switch
                        {
                            HttpRequestException { StatusCode: { } status } => $"upstream_http_{(int)status}",
                            HttpRequestException => "upstream_unreachable",
                            OperationCanceledException => "upstream_timeout",
                            JsonException or InvalidDataException => "invalid_catalog",
                            _ => "upstream_read_failed"
                        }
                    };
                }
                entries[baseUrl] = next;
            }
        }
        finally { gate.Release(); }
    }

    public static IReadOnlyList<CliProxyModel> Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (!root.TryGetProperty("data", out var items) && !root.TryGetProperty("models", out items))
                throw new InvalidDataException("Unsupported CLIProxy catalog.");
            root = items;
        }
        var models = new List<CliProxyModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? id, JsonElement item)
        {
            if (id is null || !CliProxyRules.IsValidModelId(id) || !seen.Add(id)) return;
            var efforts = new List<string>();
            if (item.ValueKind == JsonValueKind.Object)
            {
                JsonElement levels = default;
                if (!item.TryGetProperty("supported_reasoning_levels", out levels) &&
                    item.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.Object)
                    thinking.TryGetProperty("levels", out levels);
                if (levels.ValueKind == JsonValueKind.Array)
                    foreach (var level in levels.EnumerateArray())
                    {
                        var effort = level.ValueKind == JsonValueKind.String ? level.GetString() :
                            level.ValueKind == JsonValueKind.Object && level.TryGetProperty("effort", out var value) &&
                            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                        if (effort is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra" && !efforts.Contains(effort))
                            efforts.Add(effort);
                    }
            }
            var contextWindow = PositiveInteger(item, "context_window");
            var maxContextWindow = PositiveInteger(item, "max_context_window");
            var autoCompactTokenLimit = PositiveInteger(item, "auto_compact_token_limit");
            if (contextWindow > maxContextWindow)
                throw new InvalidDataException("CLIProxy context window exceeds its maximum.");
            models.Add(new(id, efforts, contextWindow, maxContextWindow, autoCompactTokenLimit));
        }
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var property in root.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                Add(property.Name, property.Value);
        else if (root.ValueKind == JsonValueKind.Array)
            foreach (var item in root.EnumerateArray())
            {
                string? id = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (item.ValueKind == JsonValueKind.Object)
                    foreach (var field in new[] { "id", "slug", "name", "model", "value" })
                        if (item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                        { id = value.GetString(); break; }
                Add(id, item);
            }
        else throw new InvalidDataException("Unsupported CLIProxy catalog.");
        if (models.Count == 0) throw new InvalidDataException("Empty CLIProxy catalog.");
        return models;
    }

    private static long? PositiveInteger(JsonElement item, string field)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(field, out var value) ||
            value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var limit) && limit > 0)
            return limit;
        throw new InvalidDataException("Invalid CLIProxy context limit.");
    }
}
