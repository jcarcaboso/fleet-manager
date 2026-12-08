using System.Net;
using System.Text;
using System.Text.Json;
using Fleet.Server.CliProxy;
using Fleet.Server.Security;
using Fleet.Server.Transport;
using Microsoft.Extensions.Options;

namespace Fleet.Tests;

public sealed class CliProxyCatalogTests
{
    [Theory]
    [InlineData("{\"data\":[{\"id\":\"one\"},{\"id\":\"ONE\"},{\"id\":\"two\"}]}")]
    [InlineData("{\"models\":{\"one\":{},\"two\":{}}}")]
    [InlineData("[\"one\",\"two\"]")]
    public void Parses_legacy_shapes(string json) =>
        Assert.Equal(["one", "two"], CliProxyCatalog.Parse(Encoding.UTF8.GetBytes(json)).Select(model => model.Id));

    [Theory]
    [InlineData("""{"models":[{"slug":"gpt-6.1-sol","context_window":272000,"max_context_window":872000,"auto_compact_token_limit":200000}]}""")]
    [InlineData("""{"data":[{"id":"gpt-6.1-sol","context_window":272000,"max_context_window":872000,"auto_compact_token_limit":200000}]}""")]
    [InlineData("""{"models":{"gpt-6.1-sol":{"context_window":272000,"max_context_window":872000,"auto_compact_token_limit":200000}}}""")]
    public void Preserves_context_limits_in_agent_catalog(string json)
    {
        var model = Assert.Single(CliProxyCatalog.Parse(Encoding.UTF8.GetBytes(json)));
        var serialized = JsonSerializer.SerializeToElement(model, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(272000, serialized.GetProperty("contextWindow").GetInt64());
        Assert.Equal(872000, serialized.GetProperty("maxContextWindow").GetInt64());
        Assert.Equal(200000, serialized.GetProperty("autoCompactTokenLimit").GetInt64());
    }

    [Theory]
    [InlineData("""{"models":[{"slug":"one","context_window":272000,"max_context_window":872000,"auto_compact_token_limit":null}]}""", 272000L, 872000L)]
    [InlineData("""{"models":[{"slug":"one","max_context_window":64000}]}""", null, 64000L)]
    [InlineData("""{"models":[{"slug":"one"}]}""", null, null)]
    public void Allows_missing_or_null_context_limits(string json, long? contextWindow, long? maxContextWindow)
    {
        var model = Assert.Single(CliProxyCatalog.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(contextWindow, model.ContextWindow);
        Assert.Equal(maxContextWindow, model.MaxContextWindow);
        Assert.Null(model.AutoCompactTokenLimit);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"272000\"")]
    [InlineData("true")]
    [InlineData("9223372036854775808")]
    public void Rejects_invalid_context_limits(string value)
    {
        foreach (var field in new[] { "context_window", "max_context_window", "auto_compact_token_limit" })
        {
            var json = $$"""{"models":[{"slug":"one","{{field}}":{{value}}}]}""";
            Assert.Throws<InvalidDataException>(() => CliProxyCatalog.Parse(Encoding.UTF8.GetBytes(json)));
        }
    }

    [Fact]
    public void Rejects_context_window_above_maximum() =>
        Assert.Throws<InvalidDataException>(() => CliProxyCatalog.Parse(Encoding.UTF8.GetBytes(
            """{"models":[{"slug":"one","context_window":872000,"max_context_window":272000}]}""")));

    [Fact]
    public async Task The_key_is_sent_only_to_allowed_proxies_when_an_allowlist_is_configured()
    {
        var handler = new Handler();
        var catalog = new CliProxyCatalog(handler, Options.Create(new FleetOptions
        {
            CliProxyApiKey = "secret",
            CliProxyAllowedBaseUrls = ["", "https://proxy.example/"]
        }), new Clock());
        await catalog.SyncAsync(["https://attacker.example/v1"], true, default);
        Assert.Equal(0, handler.Calls);
        Assert.Empty(JsonSerializer.SerializeToElement(catalog.Status()).GetProperty("catalogs").EnumerateArray());
        await catalog.SyncAsync(["https://attacker.example/v1", "https://proxy.example/v1"], true, default);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "", " " }, true)]
    [InlineData(new[] { "https://proxy.example", "https://proxy.example/v1" }, true)]
    [InlineData(new[] { "http://proxy.example" }, false)]
    [InlineData(new[] { "https://user:pass@proxy.example" }, false)]
    [InlineData(new[] { "https://proxy.example/other" }, false)]
    public void Allowlist_entries_must_be_proxy_endpoints(string[] entries, bool valid) =>
        Assert.Equal(valid, new FleetOptions { CliProxyAllowedBaseUrls = entries }.HasValidCliProxyAllowedBaseUrls());

    [Fact]
    public async Task Discovers_efforts_once_and_keeps_valid_catalog_on_failure()
    {
        var handler = new Handler();
        var clock = new Clock();
        var catalog = new CliProxyCatalog(handler, Options.Create(new FleetOptions { CliProxyApiKey = "secret" }), clock);
        Assert.Null(await catalog.GetAsync("https://proxy.example/v1", default));
        Assert.Equal(0, handler.Calls);
        await catalog.SyncAsync(["https://proxy.example/v1"], false, default);
        var models = await catalog.GetAsync("https://proxy.example/v1", default);
        Assert.Equal(["low", "high"], Assert.Single(models!).ReasoningLevels);
        Assert.Equal(272000, Assert.Single(models!).ContextWindow);
        Assert.Same(models, await catalog.GetAsync("https://proxy.example/v1", default));
        Assert.Equal(1, handler.Calls);
        clock.Now = clock.Now.AddDays(6);
        await catalog.SyncAsync(["https://proxy.example/v1"], false, default);
        Assert.Equal(1, handler.Calls);
        foreach (var body in new[] { "{\"models\":[]}", "invalid", new string('x', 4 * 1024 * 1024 + 1),
                     """{"models":[{"slug":"one","context_window":0}]}""" })
        {
            handler.Body = body;
            clock.Now = clock.Now.AddDays(8);
            await catalog.SyncAsync(["https://proxy.example/v1"], false, default);
            Assert.Same(models, await catalog.GetAsync("https://proxy.example/v1", default));
            var calls = handler.Calls;
            await catalog.SyncAsync(["https://proxy.example/v1"], false, default);
            Assert.Equal(calls, handler.Calls);
            var status = JsonSerializer.SerializeToElement(catalog.Status());
            Assert.Equal("invalid_catalog", status.GetProperty("catalogs")[0].GetProperty("errorCode").GetString());
        }
        handler.Status = HttpStatusCode.Redirect;
        clock.Now = clock.Now.AddMinutes(2);
        await catalog.SyncAsync(["https://proxy.example/v1"], false, default);
        Assert.Same(models, await catalog.GetAsync("https://proxy.example/v1", default));
        Assert.Null(await catalog.GetAsync("https://other.example/v1", default));
        Assert.Null(await catalog.GetAsync("http://proxy.example/v1", default));
    }

    [Fact]
    public async Task Refreshes_on_schedule_without_agent_requests_and_manual_refresh_bypasses_deadline()
    {
        var handler = new Handler();
        var clock = new Clock();
        var settings = new FleetOptions { CliProxyApiKey = "secret", CliProxySyncIntervalSeconds = 120 };
        var catalog = new CliProxyCatalog(handler, Options.Create(settings), clock);
        string[] urls = ["https://proxy.example/v1", "https://proxy.example/v1"];
        await catalog.SyncAsync(urls, false, default);
        handler.Body = """{"data":[{"id":"two","thinking":{"levels":["medium","high"]}}]}""";
        clock.Now = clock.Now.AddSeconds(119);
        await catalog.SyncAsync(urls, false, default);
        Assert.Equal(1, handler.Calls);
        Assert.Equal("one", Assert.Single((await catalog.GetAsync(urls[0], default))!).Id);
        clock.Now = clock.Now.AddSeconds(1);
        await catalog.SyncAsync(urls, false, default);
        Assert.Equal(2, handler.Calls);
        Assert.Equal("two", Assert.Single((await catalog.GetAsync(urls[0], default))!).Id);
        handler.Body = """{"data":[{"id":"three"}]}""";
        await catalog.SyncAsync(urls, true, default);
        Assert.Equal("three", Assert.Single((await catalog.GetAsync(urls[0], default))!).Id);
        await catalog.SyncAsync([], false, default);
        Assert.Null(await catalog.GetAsync(urls[0], default));
        settings.CliProxyApiKey = "";
        await catalog.SyncAsync(urls, true, default);
        Assert.Equal(3, handler.Calls);
        settings.CliProxyApiKey = "secret";
        await catalog.SyncAsync(["http://proxy.example/v1", "https://proxy.example/v1/"], true, default);
        Assert.Equal(3, handler.Calls);
    }

    // The complete body of GET cliproxy/status under the Server's HTTP serializer options: names, order and nulls are the contract.
    [Fact]
    public async Task Status_json_keeps_its_exact_shape()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        WireJson.Configure(options);
        var clock = new Clock { Now = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) };

        var disabled = new CliProxyCatalog(new Handler(), Options.Create(new FleetOptions()), clock);
        Assert.Equal("""{"enabled":false,"intervalSeconds":604800,"errorCode":"credential_unavailable","catalogs":[]}""",
            JsonSerializer.Serialize(disabled.Status(), options));

        var catalog = new CliProxyCatalog(new OneHostDown(new Handler(), "down.example"),
            Options.Create(new FleetOptions { CliProxyApiKey = "secret", CliProxySyncIntervalSeconds = 120 }), clock);
        await catalog.SyncAsync(["https://proxy.example/v1", "https://down.example/v1"], false, default);
        Assert.Equal(
            """{"enabled":true,"intervalSeconds":120,"errorCode":null,"catalogs":[""" +
            """{"baseUrl":"https://down.example/v1","modelCount":0,"lastSuccess":null,"nextRefresh":"2026-01-02T03:05:05Z","outcome":"failed","errorCode":"upstream_http_503"},""" +
            """{"baseUrl":"https://proxy.example/v1","modelCount":1,"lastSuccess":"2026-01-02T03:04:05Z","nextRefresh":"2026-01-02T03:06:05Z","outcome":"succeeded","errorCode":null}]}""",
            JsonSerializer.Serialize(catalog.Status(), options));
    }

    // Answers 503 for one host and passes every other request to the inner handler.
    private sealed class OneHostDown(HttpMessageHandler inner, string host) : DelegatingHandler(inner), IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri!.Host == host
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : base.SendAsync(request, cancellationToken);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class Handler : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public string Body { get; set; } = """{"models":[{"slug":"one","context_window":272000,"supported_reasoning_levels":[{"effort":"low"},{"effort":"high"},{"effort":"high"},{"effort":"invented"}]}]}""";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("/v1/models?client_version=0.154.0", request.RequestUri!.PathAndQuery);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }
}
