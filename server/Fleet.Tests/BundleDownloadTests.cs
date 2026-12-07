using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Fleet.Core.Coordination;
using Fleet.Server.Persistence;
using Fleet.Server.Transport;

namespace Fleet.Tests;

/// <summary><c>GET /agent/v1/bundles/{digest}</c>: chunked content, conditional requests and the per-Node Bundle limit.</summary>
public sealed class BundleDownloadTests(OperatorApiFixture fixture) : IClassFixture<OperatorApiFixture>
{
    private const string ContentQuery = "substring(\"Content\"";

    [Fact]
    public async Task A_bundle_larger_than_one_chunk_is_served_whole_with_its_length_and_digest_etag()
    {
        var node = await fixture.EnrollAsync("bundle-chunks");
        // Two full chunks and a partial third, so the chunk boundaries and the short last read are covered.
        var bundle = await PublishAsync(node, "bundle-chunks", 2 * BundleContentStream.ChunkSize + 12_345);
        var contentQueries = fixture.Commands.Count(ContentQuery);

        using var response = await GetAsync(node.Certificate, bundle.Digest);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(bundle.Content, await response.Content.ReadAsByteArrayAsync());
        // One query per chunk, not the whole content at once.
        Assert.Equal(3, fixture.Commands.Count(ContentQuery) - contentQueries);
        Assert.Equal(bundle.Size, response.Content.Headers.ContentLength);
        Assert.Equal($"\"{bundle.Digest}\"", response.Headers.ETag?.ToString());
        Assert.Equal("fleet.bundle/v1", Assert.Single(response.Headers.GetValues("X-Fleet-Bundle-Schema")));
    }

    [Fact]
    public async Task A_matching_if_none_match_gets_304_without_content_and_only_for_an_authorized_node()
    {
        var node = await fixture.EnrollAsync("bundle-etag");
        var other = await fixture.EnrollAsync("bundle-etag-other");
        await fixture.PublishAsync(other, "rev-bundle-etag-other");
        var bundle = await PublishAsync(node, "bundle-etag", 4_096);

        using var cached = await GetAsync(node.Certificate, bundle.Digest, $"\"{bundle.Digest}\"");
        Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
        Assert.Empty(await cached.Content.ReadAsByteArrayAsync());
        Assert.Equal($"\"{bundle.Digest}\"", cached.Headers.ETag?.ToString());

        using var stale = await GetAsync(node.Certificate, bundle.Digest, "\"" + new string('0', 64) + "\"");
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Equal(bundle.Content, await stale.Content.ReadAsByteArrayAsync());

        // Knowing the digest is not enough: a Node without the Bundle is refused before the condition is evaluated.
        using var refused = await GetAsync(other.Certificate, bundle.Digest, $"\"{bundle.Digest}\"");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task Bundle_downloads_have_their_own_per_node_bucket()
    {
        var noisy = await fixture.EnrollAsync("bundle-noisy");
        var calm = await fixture.EnrollAsync("bundle-calm");
        var bundle = await PublishAsync(noisy, "bundle-noisy", 1_024);
        var calmBundle = await PublishAsync(calm, "bundle-calm", 1_024);
        fixture.FreezeBundleRateLimit(noisy);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < BundleRequestRateLimit.Burst + 5; i++)
        {
            using var response = await GetAsync(noisy.Certificate, bundle.Digest);
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                Assert.Equal("rate_limited", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }

        Assert.Equal(BundleRequestRateLimit.Burst, statuses.Count(x => x == HttpStatusCode.OK));
        Assert.Equal(5, statuses.Count(x => x == HttpStatusCode.TooManyRequests));
        // Another Node and the noisy Node's other limited routes are unaffected.
        using var calmResponse = await GetAsync(calm.Certificate, calmBundle.Digest);
        Assert.Equal(HttpStatusCode.OK, calmResponse.StatusCode);
        var telemetry = await fixture.SendNodeAsync("/agent/v1/telemetry", noisy.Certificate, new
        {
            agentVersion = "0.15.2",
            os = new { name = "Fedora Linux", version = "44", kernel = "7.2.11-200.fc44.x86_64" },
            arch = "x86_64",
            hostname = "bundle-noisy",
            user = "fleet",
            installMethod = "binary",
            serviceManager = "systemd",
            stateDirectory = "~/.local/state/fleet-agent"
        }, "PUT");
        Assert.Equal(204, telemetry.Response.StatusCode);
    }

    private async Task<SnapshotBundle> PublishAsync(EnrolledNode node, string revision, int size)
    {
        var content = RandomNumberGenerator.GetBytes(size);
        var bundle = new SnapshotBundle(Convert.ToHexStringLower(SHA256.HashData(content)), "fleet.bundle/v1", size, content);
        await fixture.PublishRawAsync(revision, [bundle],
            [new(node.NodeId, "skills", new("home", ".agents/skills"), [new("large", bundle.Digest)])]);
        return bundle;
    }

    private async Task<HttpResponseMessage> GetAsync(X509Certificate2 certificate, string digest, string? ifNoneMatch = null)
    {
        var client = new HttpClient(fixture.Factory.Server.CreateHandler(context =>
        {
            context.Connection.ClientCertificate = certificate;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
        }))
        { BaseAddress = new Uri(OperatorApiFixture.Origin) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/agent/v1/bundles/" + digest);
        if (ifNoneMatch is not null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        var response = await client.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        client.Dispose();
        return response;
    }
}

internal static class BundleContentReading
{
    public static async Task<byte[]> ReadAllBytesAsync(this BundleContent bundle)
    {
        using var copy = new MemoryStream();
        await bundle.Content.CopyToAsync(copy);
        return copy.ToArray();
    }
}
