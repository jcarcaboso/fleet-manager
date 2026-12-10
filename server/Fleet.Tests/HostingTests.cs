using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Core.Coordination;
using Fleet.Server.CliProxy;
using Fleet.Server.Dashboard;
using Fleet.Server.Hosting;
using Fleet.Server.Persistence;
using Fleet.Server.Security;
using Fleet.Server.Transport;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;

namespace Fleet.Tests;

public sealed class HostingTests : IAsyncLifetime
{
    private const string Token = "test-only-operator-token-with-at-least-32-characters";
    private static readonly object Login = new { name = "operator", password = OperatorApiFixture.AccountPassword };
    private const string DashboardOrigin = OperatorApiFixture.DashboardOrigin;
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fleet-host-" + Guid.NewGuid().ToString("N"));
    private const string CliProxyKey = "test-cliproxy-key";
    private readonly CliProxyCatalogTests.Handler _proxyHandler = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _operator = null!;
    private readonly TestClock _clock = new();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        Directory.CreateDirectory(_directory);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Fleet test issuer", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var certificatePath = Path.Combine(_directory, "ca.pem");
        var keyPath = Path.Combine(_directory, "ca.key");
        await File.WriteAllTextAsync(certificatePath, certificate.ExportCertificatePem());
        await File.WriteAllTextAsync(keyPath, key.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Fleet"] = _postgres.GetConnectionString(),
                ["Fleet:WorkspaceId"] = "ecf620df-4637-490d-95b3-a9f81ca4c353",
                ["Fleet:OperatorTokenSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Token))),
                ["Fleet:IssuerCertificatePath"] = certificatePath,
                ["Fleet:IssuerKeyPath"] = keyPath,
                ["Fleet:CliProxyApiKey"] = CliProxyKey,
                ["Fleet:PublicUrl"] = "https://localhost",
                ["Fleet:DashboardOrigin"] = DashboardOrigin,
                ["Source:Remote"] = "",
                ["urls"] = "https://localhost:7443",
                ["Fleet:Operators:second-admin"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Token + "-second")))
            })).ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddHttpClient("cliproxy").ConfigurePrimaryHttpMessageHandler(() => _proxyHandler);
            }));
        _operator = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        _operator.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FleetDbContext>().Database.MigrateAsync();
        await OperatorApiFixture.SeedAccountAsync(_factory.Services, "operator", "admin");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Offline_node_can_only_use_expired_certificate_to_renew_and_revocation_blocks_it(bool revokeNode)
    {
        var enrolled = await EnrollNode("offline-node");
        using var certificate = enrolled.Certificate;
        // Expired 53 days ago: past the former 30-day renewal grace, within the default 90 days.
        _clock.Advance(TimeSpan.FromDays(60));
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/poll", certificate)).Response.StatusCode);
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/cliproxy/credential", certificate, method: "GET")).Response.StatusCode);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=renewed", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        var renewal = await SendNodeAsync("/agent/v1/credentials/renew", certificate, new { certificateRequestPem = csr });
        Assert.Equal(200, renewal.Response.StatusCode);
        var payload = await JsonSerializer.DeserializeAsync<JsonElement>(renewal.Response.Body);
        using var renewed = X509Certificate2.CreateFromPem(payload.GetProperty("certificatePem").GetString()!);
        Assert.Equal(200, (await SendNodeAsync("/agent/v1/poll", renewed)).Response.StatusCode);
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/poll", certificate)).Response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<IFleetCoordinator>();
        // The renewed certificate's poll already retired the old credential.
        Assert.Null(await coordinator.FindActiveNodeByCertificateAsync(
            certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant(), allowExpired: true));
        if (revokeNode) await coordinator.RevokeNodeAsync(enrolled.NodeId, "operator");
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/credentials/renew", certificate,
            new { certificateRequestPem = csr })).Response.StatusCode);
    }

    [Fact]
    public async Task A_certificate_expired_longer_than_the_renewal_grace_cannot_renew()
    {
        var enrolled = await EnrollNode("long-offline-node");
        using var certificate = enrolled.Certificate;
        // The certificate lives 7 days; 7 + 90 days of grace have passed.
        _clock.Advance(TimeSpan.FromDays(98));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=renewed", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/credentials/renew", certificate, new { certificateRequestPem = csr })).Response.StatusCode);
    }

    [Fact]
    public async Task Dashboard_issues_require_login_and_identify_current_configuration_failures()
    {
        using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/dashboard/api/issues")).StatusCode);
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        await DashboardCsrf(browser);
        (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).EnsureSuccessStatusCode();
        using var scope = _factory.Services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<FleetOptions>>().Value;
        options.CliProxyApiKey = "";
        var initial = await browser.GetFromJsonAsync<JsonElement>("/dashboard/api/issues");
        Assert.DoesNotContain(initial.GetProperty("items").EnumerateArray(), issue => issue.GetProperty("code").GetString() == "cliproxy_key_missing");
        var enrolled = await EnrollNode("diagnostic-node");
        var coordinator = scope.ServiceProvider.GetRequiredService<IFleetCoordinator>();
        await coordinator.AcceptSourceSnapshotAsync(new("diagnostics", [], [new SnapshotTarget(enrolled.NodeId,
            "ai-client/opencode", new("home", ".config/opencode"), [],
            AiClient: new("fleet.ai-client/v1", "opencode", "cliproxy", "https://proxy.example/v1"))], [], DateTimeOffset.UtcNow));
        var db = scope.ServiceProvider.GetRequiredService<FleetDbContext>();
        await db.Assignments.Where(row => row.NodeId == enrolled.NodeId.Value).ExecuteUpdateAsync(set => set.SetProperty(row => row.State, (int)ConvergenceState.Failed));
        await db.Nodes.Where(row => row.Id == enrolled.NodeId.Value).ExecuteUpdateAsync(set => set.SetProperty(row => row.LastContactAt, DateTimeOffset.UtcNow.AddDays(-1)));
        var result = await browser.GetFromJsonAsync<JsonElement>("/dashboard/api/issues");
        var codes = result.GetProperty("items").EnumerateArray().Select(issue => issue.GetProperty("code").GetString()).ToArray();
        Assert.Contains("cliproxy_key_missing", codes);
        Assert.Contains("assignment_failed", codes);
        Assert.Contains("node_not_contacting", codes);
        Assert.Contains("source_not_configured", codes);
        Assert.DoesNotContain(CliProxyKey, result.ToString());
        await db.Nodes.Where(row => row.Id == enrolled.NodeId.Value).ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, DateTimeOffset.UtcNow));
        result = await browser.GetFromJsonAsync<JsonElement>("/dashboard/api/issues");
        codes = result.GetProperty("items").EnumerateArray().Select(issue => issue.GetProperty("code").GetString()).ToArray();
        Assert.DoesNotContain("cliproxy_key_missing", codes);
        Assert.DoesNotContain("assignment_failed", codes);
        Assert.DoesNotContain("node_not_contacting", codes);
    }

    [Fact]
    public async Task Dashboard_source_sync_requires_session_origin_and_csrf_and_matches_operator_rescan()
    {
        using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        await DashboardCsrf(browser);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/dashboard/api/source/rescan", new { })).StatusCode);
        (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).EnsureSuccessStatusCode();
        browser.DefaultRequestHeaders.Remove("X-Fleet-CSRF");
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/dashboard/api/source/rescan", new { })).StatusCode);
        await DashboardCsrf(browser);
        browser.DefaultRequestHeaders.Remove("Origin");
        browser.DefaultRequestHeaders.Add("Origin", "https://attacker.invalid");
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/dashboard/api/source/rescan", new { })).StatusCode);
        browser.DefaultRequestHeaders.Remove("Origin");
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        var response = await browser.PostAsJsonAsync("/dashboard/api/source/rescan", new { });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("disabled", result.GetProperty("outcome").GetString());
        var operatorResponse = await _operator.PostAsync("/operator/v1/source/rescan", null);
        operatorResponse.EnsureSuccessStatusCode();
        Assert.Equal(result.ToString(), (await operatorResponse.Content.ReadFromJsonAsync<JsonElement>()).ToString());
    }

    [Fact]
    public async Task Dashboard_proxy_refresh_requires_session_and_csrf()
    {
        using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        await DashboardCsrf(browser);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync("/dashboard/api/cliproxy/refresh", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/dashboard/api/cliproxy/status")).StatusCode);
        (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).EnsureSuccessStatusCode();
        browser.DefaultRequestHeaders.Remove("X-Fleet-CSRF");
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync("/dashboard/api/cliproxy/refresh", null)).StatusCode);
        await DashboardCsrf(browser);
        (await browser.PostAsync("/dashboard/api/cliproxy/refresh", null)).EnsureSuccessStatusCode();
        var status = await browser.GetFromJsonAsync<JsonElement>("/dashboard/api/cliproxy/status");
        Assert.True(status.GetProperty("enabled").GetBoolean());
        Assert.Empty(status.GetProperty("catalogs").EnumerateArray());
    }

    [Fact]
    public async Task CLIProxy_catalog_of_the_source_base_url_is_available_before_any_node_is_assigned()
    {
        var repository = Path.Combine(_directory, "source");
        Directory.CreateDirectory(repository);
        await File.WriteAllTextAsync(Path.Combine(repository, "fleet.yml"), """
            schema: fleet/v2
            cliproxy:
              base-url: https://proxy.example
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes: {}

            """);
        foreach (var arguments in new string[][] { ["init", "-b", "main"], ["add", "fleet.yml"],
                     ["-c", "user.email=fixture@example.invalid", "-c", "user.name=Fleet Fixture", "commit", "-m", "proxy without nodes"] })
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = repository, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var git = System.Diagnostics.Process.Start(start)!;
            var error = await git.StandardError.ReadToEndAsync();
            await git.WaitForExitAsync();
            Assert.True(git.ExitCode == 0, error);
        }
        await using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Source:Remote"] = repository,
                ["Source:MirrorPath"] = Path.Combine(_directory, "mirror.git")
            })));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        // The scan at startup may still hold the scan lock.
        JsonElement scan;
        do scan = await (await client.PostAsync("/operator/v1/source/rescan", null)).Content.ReadFromJsonAsync<JsonElement>();
        while (scan.GetProperty("outcome").ToString() == "already_running");
        Assert.DoesNotContain(scan.GetProperty("outcome").ToString(), new[] { "invalid", "failed", "disabled" });

        (await client.PostAsync("/operator/v1/cliproxy/refresh", null)).EnsureSuccessStatusCode();
        var status = await client.GetFromJsonAsync<JsonElement>("/operator/v1/cliproxy/status");
        var catalog = Assert.Single(status.GetProperty("catalogs").EnumerateArray());
        Assert.Equal("https://proxy.example/v1", catalog.GetProperty("baseUrl").GetString());
        Assert.Equal("succeeded", catalog.GetProperty("outcome").GetString());
        var selection = await client.GetFromJsonAsync<JsonElement>("/operator/v1/cliproxy/selection");
        var entry = Assert.Single(selection.GetProperty("catalogs").EnumerateArray());
        Assert.Equal("one", Assert.Single(entry.GetProperty("models").EnumerateArray()).GetProperty("id").GetString());
        (await client.PostAsJsonAsync("/operator/v1/cliproxy/selection", new
        {
            baseUrl = "https://proxy.example/v1",
            version = 0,
            policy = new { includeNew = false, enabledFamilies = new[] { "one" }, disabledFamilies = Array.Empty<string>(), modelOverrides = new { } }
        })).EnsureSuccessStatusCode();

        // A failing proxy that no Node uses is shown on the Models page, not as a Problem.
        _proxyHandler.Status = HttpStatusCode.ServiceUnavailable;
        (await client.PostAsync("/operator/v1/cliproxy/refresh", null)).EnsureSuccessStatusCode();
        status = await client.GetFromJsonAsync<JsonElement>("/operator/v1/cliproxy/status");
        Assert.Equal("upstream_http_503", Assert.Single(status.GetProperty("catalogs").EnumerateArray()).GetProperty("errorCode").GetString());
        var issues = await client.GetFromJsonAsync<JsonElement>("/operator/v1/issues");
        Assert.DoesNotContain(issues.GetProperty("items").EnumerateArray(), issue => issue.GetProperty("code").GetString()!.StartsWith("cliproxy_"));
    }

    [Fact]
    public async Task A_node_cannot_rename_or_enroll_itself_to_an_alias_that_fleet_yml_names()
    {
        var (_, certificate) = await EnrollNode("alias-renamer");
        var repository = Path.Combine(_directory, "alias-source");
        Directory.CreateDirectory(repository);
        // reserved-node is not enrolled yet, so the scan is invalid, but the Server still learns which aliases fleet.yml names.
        await File.WriteAllTextAsync(Path.Combine(repository, "fleet.yml"), """
            schema: fleet/v2
            targets:
              skills:
                base: home
                path: .agents/skills
            nodes:
              reserved-node:
                targets:
                  skills:
                    groups: []

            """);
        foreach (var arguments in new string[][] { ["init", "-b", "main"], ["add", "fleet.yml"],
                     ["-c", "user.email=fixture@example.invalid", "-c", "user.name=Fleet Fixture", "commit", "-m", "reserve an alias"] })
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = repository, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var git = System.Diagnostics.Process.Start(start)!;
            var error = await git.StandardError.ReadToEndAsync();
            await git.WaitForExitAsync();
            Assert.True(git.ExitCode == 0, error);
        }
        await using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Source:Remote"] = repository,
                ["Source:MirrorPath"] = Path.Combine(_directory, "alias-mirror.git")
            })));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        JsonElement scan;
        do scan = await (await client.PostAsync("/operator/v1/source/rescan", null)).Content.ReadFromJsonAsync<JsonElement>();
        while (scan.GetProperty("outcome").ToString() == "already_running");
        Assert.Equal("invalid", scan.GetProperty("outcome").ToString());

        var refused = await SendNodeAsync("/agent/v1/alias", certificate, new { alias = "reserved-node" }, "PUT", factory: factory);
        Assert.Equal(409, refused.Response.StatusCode);
        Assert.Equal("node_alias_reserved",
            (await JsonSerializer.DeserializeAsync<JsonElement>(refused.Response.Body)).GetProperty("code").GetString());
        var renamed = await SendNodeAsync("/agent/v1/alias", certificate, new { alias = "free-alias" }, "PUT", factory: factory);
        Assert.Equal(200, renamed.Response.StatusCode);

        // A token that is not bound to an alias cannot enroll it either, and the refusal leaves the token usable.
        var token = (await (await client.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        using var anonymous = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var reserved = await anonymous.PostAsJsonAsync("/agent/v1/enroll",
            new { token, certificateRequestPem = csr, nodeName = "reserved-node", platform = "linux" });
        Assert.Equal(HttpStatusCode.Conflict, reserved.StatusCode);
        Assert.Equal("node_alias_reserved", (await reserved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/agent/v1/enroll",
            new { token, certificateRequestPem = csr, nodeName = "free-enrollee", platform = "linux" })).StatusCode);
    }

    [Fact]
    public async Task Enrollment_checks_the_token_before_it_signs_a_certificate()
    {
        var signing = new SigningClock(_clock);
        await using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton(provider => new NodeCertificateIssuer(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<FleetOptions>>(), signing))));
        using var anonymous = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();

        var refused = await anonymous.PostAsJsonAsync("/agent/v1/enroll",
            new { token = "not-a-token", certificateRequestPem = csr, nodeName = "unsigned-node", platform = "linux" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("invalid_enrollment", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(0, signing.Issued);

        // The same request with a valid token signs exactly one certificate.
        using var operatorClient = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        operatorClient.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var token = (await (await operatorClient.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/agent/v1/enroll",
            new { token, certificateRequestPem = csr, nodeName = "signed-node", platform = "linux" })).StatusCode);
        Assert.Equal(1, signing.Issued);
    }

    [Fact]
    public async Task Exhausted_enrollment_limit_does_not_block_dashboard_sign_in()
    {
        // A fresh host, so the per-address buckets start empty.
        await using var factory = _factory.WithWebHostBuilder(_ => { });
        using var anonymous = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 21; i++)
            statuses.Add((await anonymous.PostAsJsonAsync("/agent/v1/enroll",
                new { token = "not-a-token", certificateRequestPem = "not a request", nodeName = "nat-node", platform = "linux" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses[..^1]);

        using var browser = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        await DashboardCsrf(browser);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).StatusCode);
    }

    [Fact]
    public async Task Dashboard_sessions_require_csrf_and_cannot_authenticate_as_operators_or_nodes()
    {
        using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        var page = await browser.GetAsync("/enroll");
        page.EnsureSuccessStatusCode();
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/dashboard/api/nodes")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).StatusCode);
        await DashboardCsrf(browser);
        var login = await browser.PostAsJsonAsync("/dashboard/api/login", Login);
        login.EnsureSuccessStatusCode();
        var sessionCookie = login.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("__Host-Fleet-Session=", StringComparison.Ordinal));
        Assert.Contains("secure", sessionCookie);
        Assert.Contains("httponly", sessionCookie);
        Assert.Contains("samesite=strict", sessionCookie);
        Assert.DoesNotContain(OperatorApiFixture.AccountPassword, sessionCookie);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/dashboard/api/nodes")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/operator/v1/nodes")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync("/agent/v1/poll", null)).StatusCode);
        await DashboardCsrf(browser);
        browser.DefaultRequestHeaders.Remove("Origin");
        browser.DefaultRequestHeaders.Add("Origin", "https://attacker.invalid");
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/dashboard/api/enrollment-links", new { alias = "blocked" })).StatusCode);
        browser.DefaultRequestHeaders.Remove("Origin");
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        (await browser.PostAsJsonAsync("/dashboard/api/logout", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/dashboard/api/session")).StatusCode);
    }

    [Fact]
    public async Task Dashboard_sessions_slide_with_activity_keep_csrf_working_and_end_after_the_idle_timeout()
    {
        using var browser = await SignedInBrowserAsync();
        // Past half of the 8-hour idle window: the request renews the cookie.
        _clock.Advance(TimeSpan.FromHours(4) + TimeSpan.FromMinutes(1));
        var renewed = await browser.GetAsync("/dashboard/api/session");
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.Contains(renewed.Headers.GetValues("Set-Cookie"), x => x.StartsWith("__Host-Fleet-Session=", StringComparison.Ordinal));
        // The CSRF token fetched before the renewal still works with the renewed cookie.
        (await browser.PostAsJsonAsync("/dashboard/api/enrollment-links", new { alias = "after-renewal", expiresInSeconds = 900 })).EnsureSuccessStatusCode();
        // 12 hours after sign-in, but less than 8 since the renewal.
        _clock.Advance(TimeSpan.FromHours(7) + TimeSpan.FromMinutes(59));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/dashboard/api/session")).StatusCode);
        _clock.Advance(TimeSpan.FromHours(8) + TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/dashboard/api/session")).StatusCode);
    }

    [Fact]
    public async Task Dashboard_sessions_end_a_day_after_sign_in_however_active()
    {
        using var browser = await SignedInBrowserAsync();
        var elapsed = TimeSpan.Zero;
        // A request every 5 hours renews the cookie each time, so only the absolute cap can end the session.
        while (elapsed + TimeSpan.FromHours(5) < TimeSpan.FromDays(1))
        {
            _clock.Advance(TimeSpan.FromHours(5));
            elapsed += TimeSpan.FromHours(5);
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/dashboard/api/session")).StatusCode);
        }
        _clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/dashboard/api/session")).StatusCode);
    }

    [Fact]
    public async Task Signing_out_ends_the_session_on_the_server_so_a_copied_cookie_is_rejected_but_other_sessions_continue()
    {
        var (browser, copied) = await SignedInBrowserWithCookieAsync();
        using var _ = browser;
        using var otherBrowser = await SignedInBrowserAsync();
        Assert.Equal(HttpStatusCode.OK, await ReplayAsync(copied, "/dashboard/api/session"));

        (await browser.PostAsJsonAsync("/dashboard/api/logout", new { })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, await ReplayAsync(copied, "/dashboard/api/session"));
        Assert.Equal(HttpStatusCode.Unauthorized, await ReplayAsync(copied, "/dashboard/api/nodes"));
        Assert.Equal(HttpStatusCode.OK, (await otherBrowser.GetAsync("/dashboard/api/session")).StatusCode);
    }

    [Fact]
    public async Task Signing_in_again_ends_the_session_the_browser_had()
    {
        var (browser, copied) = await SignedInBrowserWithCookieAsync();
        using var _ = browser;
        (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, await ReplayAsync(copied, "/dashboard/api/session"));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/dashboard/api/session")).StatusCode);
    }

    /// <summary>A signed-in browser and a copy of its session cookie, as someone who took it from the browser profile would hold it.</summary>
    private async Task<(HttpClient Browser, string Cookie)> SignedInBrowserWithCookieAsync()
    {
        var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        await DashboardCsrf(browser);
        var login = await browser.PostAsJsonAsync("/dashboard/api/login", Login);
        login.EnsureSuccessStatusCode();
        await DashboardCsrf(browser);
        return (browser, login.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("__Host-Fleet-Session=", StringComparison.Ordinal)).Split(';')[0]);
    }

    private async Task<HttpStatusCode> ReplayAsync(string cookie, string path)
    {
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task A_dashboard_session_without_its_sign_in_time_is_rejected()
    {
        using var scope = _factory.Services.CreateScope();
        var account = await scope.ServiceProvider.GetRequiredService<FleetDbContext>().OperatorAccounts.SingleAsync(x => x.Name == "operator");
        var format = _factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(DashboardEndpoints.Scheme).TicketDataFormat;
        var now = _clock.GetUtcNow();
        var sessions = _factory.Services.GetRequiredService<DashboardSessions>();
        string Cookie(bool withSignInTime, bool withSessionId = true)
        {
            List<Claim> claims =
            [
                new(ClaimTypes.NameIdentifier, account.Name), new("fleet:account-id", account.Id.ToString("D")),
                new("fleet:account-stamp", account.SecurityStamp.ToString("D")), new(OperatorScopeNames.ClaimType, account.Scope),
                new("fleet:must-change-password", "false")
            ];
            if (withSignInTime) claims.Add(new("fleet:signed-in-at", now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
            if (withSessionId) claims.Add(new("fleet:session-id", sessions.Start(account.Id, now.AddHours(1))));
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, DashboardEndpoints.Scheme)),
                new AuthenticationProperties { IssuedUtc = now, ExpiresUtc = now.AddMinutes(30) }, DashboardEndpoints.Scheme);
            return "__Host-Fleet-Session=" + format.Protect(ticket);
        }
        using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        async Task<HttpStatusCode> SessionWith(string cookie)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/dashboard/api/session");
            request.Headers.Add("Cookie", cookie);
            return (await browser.SendAsync(request)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, await SessionWith(Cookie(withSignInTime: true)));
        // A session issued before the absolute cap existed carries no sign-in time.
        Assert.Equal(HttpStatusCode.Unauthorized, await SessionWith(Cookie(withSignInTime: false)));
        // A session issued before sign-out could end it on the Server carries no session id. Upgrading signs everyone out once anyway,
        // because the cookie keys do not survive a restart.
        Assert.Equal(HttpStatusCode.Unauthorized, await SessionWith(Cookie(withSignInTime: true, withSessionId: false)));
    }

    private async Task<HttpClient> SignedInBrowserAsync()
    {
        var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        await DashboardCsrf(browser);
        (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).EnsureSuccessStatusCode();
        await DashboardCsrf(browser);
        return browser;
    }

    [Fact]
    public async Task Dashboard_links_embed_public_trust_bind_alias_and_support_revocation()
    {
        using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        await DashboardCsrf(browser);
        (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).EnsureSuccessStatusCode();
        await DashboardCsrf(browser);
        var response = await browser.PostAsJsonAsync("/dashboard/api/enrollment-links", new { alias = "link-node", expiresInSeconds = 900 });
        response.EnsureSuccessStatusCode();
        var linkResponse = await response.Content.ReadFromJsonAsync<JsonElement>();
        var link = new Uri(linkResponse.GetProperty("link").GetString()!);
        Assert.Equal("https://localhost/enroll", link.GetLeftPart(UriPartial.Path));
        Assert.Empty(link.Query);
        Assert.StartsWith("#fleet-v1=", link.Fragment);
        var payload = JsonSerializer.Deserialize<JsonElement>(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(link.Fragment[10..]));
        Assert.Equal(1, payload.GetProperty("version").GetInt32());
        Assert.Equal("https://localhost", payload.GetProperty("serverUrl").GetString());
        Assert.Equal("link-node", payload.GetProperty("alias").GetString());
        Assert.DoesNotContain("PRIVATE KEY", payload.GetProperty("caPem").GetString());
        using var ca = X509Certificate2.CreateFromPem(payload.GetProperty("caPem").GetString()!);
        using var expectedCa = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Path.Combine(_directory, "ca.pem")));
        Assert.Equal(expectedCa.RawData, ca.RawData);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        var token = payload.GetProperty("token").GetString();
        var mismatch = await browser.PostAsJsonAsync("/agent/v1/enroll", new { token, nodeName = "wrong-node", platform = "linux", certificateRequestPem = csr });
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        var body = new { token, nodeName = "link-node", platform = "linux", certificateRequestPem = csr };
        var enrolled = await browser.PostAsJsonAsync("/agent/v1/enroll", body);
        enrolled.EnsureSuccessStatusCode();
        Assert.Equal(await enrolled.Content.ReadAsStringAsync(), await (await browser.PostAsJsonAsync("/agent/v1/enroll", body)).Content.ReadAsStringAsync());
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var otherCsr = new CertificateRequest("CN=ignored", otherKey, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/agent/v1/enroll", new { token, nodeName = "link-node", platform = "linux", certificateRequestPem = otherCsr })).StatusCode);
        (await browser.PostAsJsonAsync($"/dashboard/api/enrollment-links/{linkResponse.GetProperty("id").GetGuid()}/revoke", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/agent/v1/enroll", body)).StatusCode);
        Assert.DoesNotContain(token!, await _operator.GetStringAsync("/operator/v1/audit"));
    }

    private static async Task DashboardCsrf(HttpClient browser)
    {
        var response = await browser.GetFromJsonAsync<JsonElement>("/dashboard/api/csrf");
        browser.DefaultRequestHeaders.Remove("X-Fleet-CSRF");
        browser.DefaultRequestHeaders.Add("X-Fleet-CSRF", response.GetProperty("token").GetString());
    }

    [Fact]
    public async Task Dashboard_revoke_and_remove_block_access_delete_owned_records_and_free_alias()
    {
        using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
        await DashboardCsrf(browser);
        (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).EnsureSuccessStatusCode();
        await DashboardCsrf(browser);
        var authorization = await _operator.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 });
        var token = (await authorization.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        var enrollmentBody = new { token, nodeName = "remove-me", platform = "linux", certificateRequestPem = csr };
        var enrollment = await browser.PostAsJsonAsync("/agent/v1/enroll", enrollmentBody);
        enrollment.EnsureSuccessStatusCode();
        var identity = await enrollment.Content.ReadFromJsonAsync<JsonElement>();
        var id = identity.GetProperty("nodeId").GetGuid();
        using var certificate = X509Certificate2.CreateFromPem(identity.GetProperty("certificatePem").GetString()!);
        var route = $"/dashboard/api/nodes/{id}";
        using var anonymous = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(route + "/remove", new { alias = "remove-me" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(route + "/revoke", new { })).StatusCode);
        browser.DefaultRequestHeaders.Remove("X-Fleet-CSRF");
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync(route + "/remove", new { alias = "remove-me" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync(route + "/revoke", new { })).StatusCode);
        await DashboardCsrf(browser);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsJsonAsync(route + "/remove", new { alias = "different" })).StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var coordinator = scope.ServiceProvider.GetRequiredService<IFleetCoordinator>();
            var bytes = Encoding.UTF8.GetBytes("shared bundle");
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await coordinator.AcceptSourceSnapshotAsync(new("remove-test", [new(digest, "fleet.bundle/v1", bytes.Length, bytes)],
                [new(new(id), "skills", new("home", ".agents/skills"), [new("test", digest)])], [], DateTimeOffset.UtcNow));
        }
        Assert.Equal(200, (await SendNodeAsync("/agent/v1/poll", certificate)).Response.StatusCode);
        (await browser.PostAsJsonAsync(route + "/revoke", new { })).EnsureSuccessStatusCode();
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/poll", certificate)).Response.StatusCode);
        var nodes = await browser.GetFromJsonAsync<JsonElement>("/dashboard/api/nodes");
        Assert.True(Assert.Single(nodes.GetProperty("items").EnumerateArray()).GetProperty("revoked").GetBoolean());
        (await browser.PostAsJsonAsync(route + "/remove", new { alias = "remove-me" })).EnsureSuccessStatusCode();
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/poll", certificate)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/agent/v1/enroll", enrollmentBody)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsJsonAsync(route + "/remove", new { alias = "remove-me" })).StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FleetDbContext>();
            Assert.False(await db.Nodes.AnyAsync(x => x.Id == id));
            Assert.False(await db.Credentials.AnyAsync(x => x.NodeId == id));
            Assert.False(await db.Assignments.AnyAsync(x => x.NodeId == id));
            Assert.False(await db.Attempts.AnyAsync(x => x.NodeId == id));
            Assert.False(await db.Enrollments.AnyAsync(x => x.NodeId == id));
            Assert.True(await db.Bundles.AnyAsync());
            Assert.True(await db.AuditEvents.AnyAsync(x => x.NodeId == id && x.Action == "node_removed"));
        }
        var freshTokenResponse = await _operator.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 });
        var freshToken = (await freshTokenResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var replacement = await browser.PostAsJsonAsync("/agent/v1/enroll", new { token = freshToken, nodeName = "remove-me", platform = "linux", certificateRequestPem = csr });
        replacement.EnsureSuccessStatusCode();
        var replacementId = (await replacement.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nodeId").GetGuid();
        Assert.NotEqual(id, replacementId);
        // Direct removal also disables an active Node without a separate revoke click.
        (await browser.PostAsJsonAsync($"/dashboard/api/nodes/{replacementId}/remove", new { alias = "remove-me" })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Operator_and_node_credentials_cannot_cross_interfaces()
    {
        using var anonymous = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        foreach (var route in new[] { "nodes", "rollouts", "warnings", "desired-revisions", "audit", "metrics" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/operator/v1/" + route)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await _operator.GetAsync("/operator/v1/" + route)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _operator.PostAsync("/agent/v1/poll", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _operator.PutAsJsonAsync("/agent/v1/alias", new { alias = "operator-alias" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync("/agent/v1/alias", new { alias = "anonymous-alias" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _operator.GetAsync("/operator/v1/nodes?limit=201")).StatusCode);
        using var http = _factory.CreateClient(new() { BaseAddress = new Uri("http://localhost") });
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/operator/v1/nodes")).StatusCode);
        foreach (var document in new[] { "agent", "operator" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/openapi/{document}.json")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await _operator.GetAsync($"/openapi/{document}.json")).StatusCode);
        }
    }

    [Fact]
    public async Task Named_operator_is_audited_and_metrics_do_not_expose_credentials()
    {
        using var second = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        second.DefaultRequestHeaders.Authorization = new("Bearer", Token + "-second");
        (await second.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 })).EnsureSuccessStatusCode();
        var audit = await _operator.GetFromJsonAsync<JsonElement>("/operator/v1/audit");
        Assert.Contains(audit.GetProperty("items").EnumerateArray(), item => item.GetProperty("actor").GetString() == "second-admin");
        var metrics = await _operator.GetStringAsync("/operator/v1/metrics");
        Assert.DoesNotContain(Token, metrics);
        Assert.DoesNotContain("second-admin", metrics);
        Assert.Contains("operator.ok", metrics);
    }

    [Fact]
    public async Task Readiness_rejects_a_database_bound_to_another_workspace()
    {
        Assert.Equal(HttpStatusCode.OK, (await _operator.GetAsync("/health/ready")).StatusCode);
        using var scope = _factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<FleetDbContext>();
        // Seeding the dashboard account bound the database to this Workspace; rebind it to another one (accounts cascade away).
        await database.Database.ExecuteSqlRawAsync("DELETE FROM workspaces");
        database.Workspaces.Add(new WorkspaceRow { Id = Guid.NewGuid(), Name = "other" });
        await database.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _operator.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Fake_agent_enrolls_downloads_reports_and_loses_access_after_revocation()
    {
        var tokenResponse = await _operator.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 });
        tokenResponse.EnsureSuccessStatusCode();
        var token = (await tokenResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        var body = new { token, certificateRequestPem = csr, nodeName = "test-node", platform = "linux" };
        using var anonymous = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var enrollment = await anonymous.PostAsJsonAsync("/agent/v1/enroll", body);
        enrollment.EnsureSuccessStatusCode();
        var firstBytes = await enrollment.Content.ReadAsByteArrayAsync();
        var retry = await anonymous.PostAsJsonAsync("/agent/v1/enroll", body);
        Assert.Equal(firstBytes, await retry.Content.ReadAsByteArrayAsync());
        var issued = JsonSerializer.Deserialize<JsonElement>(firstBytes);
        var nodeId = new NodeId(issued.GetProperty("nodeId").GetGuid());
        var credentialId = issued.GetProperty("credentialId").GetGuid();
        using var certificate = X509Certificate2.CreateFromPem(issued.GetProperty("certificatePem").GetString()!);
        var rename = await SendNodeAsync("/agent/v1/alias", certificate, new { alias = "Renamed-Node" }, "PUT");
        Assert.Equal(200, rename.Response.StatusCode);
        var renamed = await JsonSerializer.DeserializeAsync<JsonElement>(rename.Response.Body);
        Assert.Equal(nodeId.Value, renamed.GetProperty("nodeId").GetGuid());
        Assert.Equal("Renamed-Node", renamed.GetProperty("alias").GetString());
        var content = Encoding.UTF8.GetBytes("opaque test bundle");
        var digest = Convert.ToHexStringLower(SHA256.HashData(content));
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IFleetCoordinator>().AcceptSourceSnapshotAsync(new(
                "test-revision", [new(digest, "fleet.bundle/v1", content.Length, content)],
                [new(nodeId, "skills", new("home", ".agents/skills"), [new("example", digest)])], [], DateTimeOffset.UtcNow));
        }
        var poll = await SendNodeAsync("/agent/v1/poll", certificate);
        Assert.Equal(200, poll.Response.StatusCode);
        var assignment = (await JsonSerializer.DeserializeAsync<JsonElement>(poll.Response.Body)).GetProperty("assignment");
        var attemptId = assignment.GetProperty("attemptId").GetGuid();
        var bundle = await SendNodeAsync("/agent/v1/bundles/" + digest, certificate, method: "GET");
        Assert.Equal(200, bundle.Response.StatusCode);
        using var bytes = new MemoryStream();
        await bundle.Response.Body.CopyToAsync(bytes);
        Assert.Equal(content, bytes.ToArray());
        var report = new { attemptId, state = "succeeded" };
        Assert.Equal(200, (await SendNodeAsync("/agent/v1/reports", certificate, report)).Response.StatusCode);
        var duplicate = await SendNodeAsync("/agent/v1/reports", certificate, report);
        Assert.Equal("duplicate", (await JsonSerializer.DeserializeAsync<JsonElement>(duplicate.Response.Body)).GetProperty("outcome").GetString());
        Assert.Equal(401, (await SendNodeAsync("/operator/v1/nodes", certificate, method: "GET")).Response.StatusCode);
        (await _operator.PostAsync($"/operator/v1/credentials/{credentialId:D}/revoke", null)).EnsureSuccessStatusCode();
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/poll", certificate)).Response.StatusCode);
        Assert.Equal(401, (await SendNodeAsync("/agent/v1/alias", certificate, new { alias = "revoked" }, "PUT")).Response.StatusCode);
    }

    [Fact]
    public async Task Agents_that_send_no_protocol_version_are_version_1_and_get_the_fixture_shapes()
    {
        // Every Agent released before the header existed enrolls and polls exactly as before.
        var authorization = await _operator.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 });
        var token = (await authorization.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        using var anonymous = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var enrollment = await anonymous.PostAsJsonAsync("/agent/v1/enroll",
            new { token, certificateRequestPem = csr, nodeName = "protocol-unversioned", platform = "linux" });
        Assert.Equal(HttpStatusCode.OK, enrollment.StatusCode);
        Assert.Equal("1-1", Assert.Single(enrollment.Headers.GetValues(AgentProtocolVersion.SupportedHeader)));
        var enrolled = JsonNode.Parse(await enrollment.Content.ReadAsStringAsync())!;
        ContractShape.AssertMatches("enroll-response.json", enrolled, "agent");
        var certificate = X509Certificate2.CreateFromPem(enrolled["certificatePem"]!.GetValue<string>());

        foreach (var protocol in new string?[] { null, "1" })
        {
            var poll = await SendNodeAsync("/agent/v1/poll", certificate, capabilities: "disk-usage,agent-update", protocol: protocol);
            Assert.Equal(200, poll.Response.StatusCode);
            Assert.Equal("1-1", poll.Response.Headers[AgentProtocolVersion.SupportedHeader].ToString());
            ContractShape.AssertMatches("poll-response-idle.json", (await JsonNode.ParseAsync(poll.Response.Body))!, "agent");
        }
    }

    [Theory]
    [InlineData("2")]
    [InlineData("0")]
    [InlineData("one")]
    public async Task Unsupported_protocol_versions_are_refused_before_authentication_and_body_binding(string protocol)
    {
        var node = await EnrollNode("protocol-" + protocol);
        var cases = new (string Path, X509Certificate2? Certificate, object? Body, string Method)[]
        {
            ("/agent/v1/poll", node.Certificate, null, "POST"),
            // No client certificate: still the protocol refusal, not 401.
            ("/agent/v1/poll", null, null, "POST"),
            // A body this Server's binding would reject: the version is checked first.
            ("/agent/v1/telemetry", node.Certificate, new { agentVersion = "9.0.0", renamedOs = new { } }, "PUT"),
            ("/agent/v1/enroll", null, new { token = "not-checked" }, "POST"),
        };
        foreach (var (path, certificate, body, method) in cases)
        {
            var refused = await SendNodeAsync(path, certificate, body, method, protocol: protocol);
            Assert.Equal(400, refused.Response.StatusCode);
            Assert.Equal("1-1", refused.Response.Headers[AgentProtocolVersion.SupportedHeader].ToString());
            AgentContract.AssertEqual("error-agent-protocol-unsupported.json", await JsonNode.ParseAsync(refused.Response.Body));
        }
        // Routes outside /agent/v1 ignore the header.
        Assert.Equal(200, (await SendNodeAsync("/health/live", null, method: "GET", protocol: protocol)).Response.StatusCode);
    }

    [Fact]
    public async Task A_report_for_an_Attempt_the_Server_does_not_have_is_attempt_not_found()
    {
        // The Agent drops a saved report on exactly this answer, so it is part of the protocol.
        var node = await EnrollNode("report-unknown-attempt");
        var report = await SendNodeAsync("/agent/v1/reports", node.Certificate,
            new { attemptId = Guid.NewGuid(), state = "succeeded" });
        Assert.Equal(404, report.Response.StatusCode);
        AgentContract.AssertEqual("error-attempt-not-found.json", await JsonNode.ParseAsync(report.Response.Body));
    }

    [Fact]
    public async Task The_CLIProxy_key_is_not_served_for_a_proxy_outside_the_allowlist()
    {
        var node = await EnrollNode("cliproxy-elsewhere");
        // Published before the allowlist existed, or by a manifest the allowlist would now reject.
        var proxyTarget = new SnapshotTarget(node.NodeId, "ai-client/codex", new("home", ".codex"), [],
            AiClient: new("fleet.ai-client/v1", "codex", "cliproxy", "https://attacker.example/v1"));
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IFleetCoordinator>().AcceptSourceSnapshotAsync(new(
                "cliproxy-elsewhere", [], [proxyTarget], [], DateTimeOffset.UtcNow));
        await using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Fleet:CliProxyAllowedBaseUrls:0"] = "https://proxy.example" })));

        var refused = await SendNodeAsync("/agent/v1/cliproxy/credential", node.Certificate, method: "GET", factory: factory);
        Assert.Equal(403, refused.Response.StatusCode);
        var body = Encoding.UTF8.GetString(((MemoryStream)refused.Response.Body).ToArray());
        Assert.DoesNotContain(CliProxyKey, body);
        AgentContract.AssertEqual("error-cliproxy-base-url-not-allowed.json", JsonNode.Parse(body));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var calls = _proxyHandler.Calls;
        (await client.PostAsync("/operator/v1/cliproxy/refresh", null)).EnsureSuccessStatusCode();
        Assert.Equal(calls, _proxyHandler.Calls);
        // Keep the other proxy out of the catalogs of later tests, which run without the allowlist.
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IFleetCoordinator>().RevokeNodeAsync(node.NodeId, "operator");
    }

    [Theory]
    [InlineData("credential")]
    [InlineData("models")]
    public async Task CLIProxy_resources_are_served_only_to_nodes_with_a_current_proxy_assignment(string resource)
    {
        var assigned = await EnrollNode("cliproxy-assigned");
        var unassigned = await EnrollNode("cliproxy-unassigned");
        var proxyTarget = new SnapshotTarget(assigned.NodeId, "ai-client/codex", new("home", ".codex"), [],
            AiClient: new("fleet.ai-client/v1", "codex", "cliproxy", "https://proxy.example/v1"));
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IFleetCoordinator>().AcceptSourceSnapshotAsync(new(
                "cliproxy-assignment", [], [proxyTarget], [], DateTimeOffset.UtcNow));

        _proxyHandler.Body = """{"data":[{"id":"one"},{"id":"two","context_window":272000,"max_context_window":872000,"auto_compact_token_limit":200000}]}""";
        (await _operator.PostAsync("/operator/v1/cliproxy/refresh", null)).EnsureSuccessStatusCode();
        var status = await _operator.GetFromJsonAsync<JsonElement>("/operator/v1/cliproxy/status");
        Assert.Equal(604800, status.GetProperty("intervalSeconds").GetInt32());
        Assert.Equal(2, Assert.Single(status.GetProperty("catalogs").EnumerateArray()).GetProperty("modelCount").GetInt32());
        var route = $"/agent/v1/cliproxy/{resource}";
        if (resource == "models")
        {
            using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            browser.DefaultRequestHeaders.Add("Origin", DashboardOrigin);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await browser.GetAsync("/dashboard/api/cliproxy/selection")).StatusCode);
            await DashboardCsrf(browser);
            (await browser.PostAsJsonAsync("/dashboard/api/login", Login)).EnsureSuccessStatusCode();
            var selection = await browser.GetFromJsonAsync<JsonElement>("/dashboard/api/cliproxy/selection");
            var entry = Assert.Single(selection.GetProperty("catalogs").EnumerateArray());
            Assert.Equal(2, entry.GetProperty("models").GetArrayLength());
            Assert.True(entry.GetProperty("policy").GetProperty("skipClaudeModelsForOtherClients").GetBoolean());
            var version = entry.GetProperty("version").GetInt64();
            browser.DefaultRequestHeaders.Remove("X-Fleet-CSRF");
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/dashboard/api/cliproxy/selection",
                new { baseUrl = "https://proxy.example/v1", version, policy = new { includeNew = true, enabledFamilies = Array.Empty<string>(), disabledFamilies = Array.Empty<string>(), modelOverrides = new { one = false } } })).StatusCode);
            await DashboardCsrf(browser);
            var save = await browser.PostAsJsonAsync("/dashboard/api/cliproxy/selection",
                new { baseUrl = "https://proxy.example/v1", version, policy = new { includeNew = true, skipClaudeModelsForOtherClients = false, enabledFamilies = Array.Empty<string>(), disabledFamilies = Array.Empty<string>(), modelOverrides = new { one = false } } });
            save.EnsureSuccessStatusCode();
        }
        var allowed = await SendNodeAsync(route, assigned.Certificate, method: "GET");

        Assert.Equal(200, allowed.Response.StatusCode);
        if (resource == "credential")
            Assert.Equal(CliProxyKey, Encoding.UTF8.GetString(((MemoryStream)allowed.Response.Body).ToArray()));
        else
        {
            var catalog = await JsonSerializer.DeserializeAsync<JsonElement>(allowed.Response.Body);
            Assert.Equal("https://proxy.example/v1", catalog.GetProperty("baseUrl").GetString());
            Assert.Equal("two", catalog.GetProperty("models")[0].GetProperty("id").GetString());
            Assert.Equal(272000, catalog.GetProperty("models")[0].GetProperty("contextWindow").GetInt64());
            Assert.Equal(872000, catalog.GetProperty("models")[0].GetProperty("maxContextWindow").GetInt64());
            Assert.Equal(200000, catalog.GetProperty("models")[0].GetProperty("autoCompactTokenLimit").GetInt64());
            Assert.False(catalog.GetProperty("skipClaudeModelsForOtherClients").GetBoolean());
            Assert.False(catalog.TryGetProperty("clientRouting", out _));
            var routed = await SendNodeAsync($"{route}?clientRouting=true", assigned.Certificate, method: "GET");
            Assert.Equal(200, routed.Response.StatusCode);
            var routing = (await JsonSerializer.DeserializeAsync<JsonElement>(routed.Response.Body)).GetProperty("clientRouting");
            Assert.Equal(["claude", "codex", "opencode"], routing.GetProperty("claude").Deserialize<string[]>()!);
            Assert.Equal(["codex", "opencode"], routing.GetProperty("gpt").Deserialize<string[]>()!);
            Assert.Equal(["opencode"], routing.GetProperty("other").Deserialize<string[]>()!);
            // An Agent that announces antigravity also receives the Gemini group and the antigravity client.
            var antigravityRouted = await SendNodeAsync($"{route}?clientRouting=true", assigned.Certificate,
                method: "GET", capabilities: "antigravity");
            Assert.Equal(200, antigravityRouted.Response.StatusCode);
            var antigravityRouting = (await JsonSerializer.DeserializeAsync<JsonElement>(antigravityRouted.Response.Body)).GetProperty("clientRouting");
            Assert.Equal(4, antigravityRouting.EnumerateObject().Count());
            Assert.Equal(["antigravity"], antigravityRouting.GetProperty("gemini").Deserialize<string[]>()!);
        }
        Assert.Equal("no-store", allowed.Response.Headers.CacheControl.ToString());
        Assert.Equal(403, (await SendNodeAsync(route, unassigned.Certificate, method: "GET")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _operator.GetAsync(route)).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var options = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<FleetOptions>>().Value;
            options.CliProxyApiKey = "";
            try
            {
                var unavailable = await SendNodeAsync(route, assigned.Certificate, method: "GET");
                Assert.Equal(503, unavailable.Response.StatusCode);
                Assert.Equal($"cliproxy_{resource}_unavailable",
                    (await JsonSerializer.DeserializeAsync<JsonElement>(unavailable.Response.Body)).GetProperty("code").GetString());
            }
            finally { options.CliProxyApiKey = CliProxyKey; }
        }

        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IFleetCoordinator>().AcceptSourceSnapshotAsync(new(
                "native-assignment", [], [proxyTarget with { AiClient = new("fleet.ai-client/v1", "codex", "native") }], [], DateTimeOffset.UtcNow));
        Assert.Equal(403, (await SendNodeAsync(route, assigned.Certificate, method: "GET")).Response.StatusCode);
        (await _operator.PostAsync($"/operator/v1/nodes/{assigned.NodeId.Value:D}/revoke", null)).EnsureSuccessStatusCode();
        Assert.Equal(401, (await SendNodeAsync(route, assigned.Certificate, method: "GET")).Response.StatusCode);
        (await _operator.PostAsync("/operator/v1/cliproxy/refresh", null)).EnsureSuccessStatusCode();
        status = await _operator.GetFromJsonAsync<JsonElement>("/operator/v1/cliproxy/status");
        Assert.Empty(status.GetProperty("catalogs").EnumerateArray());
    }

    [Theory]
    [InlineData("codex", ".codex", "ClAuDe-one", "claude", 409)]
    [InlineData("opencode", ".config/opencode", "ClAuDe-one", "claude", 409)]
    [InlineData("claude", ".claude", "ClAuDe-one", "claude", 200)]
    [InlineData("claude", ".claude", "GpT-one", "gpt", 409)]
    [InlineData("codex", ".codex", "gemini-one", "gemini", 409)]
    [InlineData("antigravity", ".gemini", "gemini-one", "gemini", 200)]
    public async Task Routing_checks_pinned_models_for_the_assigned_client(string client, string path, string model, string group, int expectedStatus)
    {
        var node = await EnrollNode("claude-policy");
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IFleetCoordinator>().AcceptSourceSnapshotAsync(new(
            "claude-pin", [], [new(node.NodeId, $"ai-client/{client}", new("home", path), [],
                AiClient: new("fleet.ai-client/v1", client, "cliproxy", "https://proxy.example/v1", model))],
            [], DateTimeOffset.UtcNow));
        _proxyHandler.Body = """{"data":[{"id":"GpT-one"},{"id":"ClAuDe-one"},{"id":"gemini-one"}]}""";
        (await _operator.PostAsync("/operator/v1/cliproxy/refresh", null)).EnsureSuccessStatusCode();
        var store = scope.ServiceProvider.GetRequiredService<CliProxySelectionStore>();
        var policy = new CliProxySelectionPolicy(true, [], new(StringComparer.Ordinal), []);
        var result = await store.SaveAsync("https://proxy.example/v1", 0, policy, default);
        Assert.Equal(expectedStatus, result.Status);
        if (expectedStatus == 409)
            Assert.Equal("pinned_model_excluded", JsonSerializer.SerializeToElement(result.Body).GetProperty("code").GetString());
        Assert.Equal(200, (await store.SaveAsync("https://proxy.example/v1", expectedStatus == 200 ? 1 : 0,
            policy with { ClientRouting = new() { [group] = [client] } }, default)).Status);
    }

    [Fact]
    public async Task Operator_alias_changes_validate_names_preserve_identity_and_audit_the_operator()
    {
        using var anonymous = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        async Task<JsonElement> Enroll(string alias)
        {
            var authorization = await _operator.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 });
            var token = (await authorization.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
            var response = await anonymous.PostAsJsonAsync("/agent/v1/enroll", new { token, certificateRequestPem = csr, nodeName = alias, platform = "linux" });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        var node = await Enroll("before/with space");
        await Enroll("occupied");
        const string route = "/operator/v1/nodes/rename";
        var request = new { currentAlias = "before/with space", alias = "after?#" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(route, request)).StatusCode);
        using var certificate = X509Certificate2.CreateFromPem(node.GetProperty("certificatePem").GetString()!);
        Assert.Equal(401, (await SendNodeAsync(route, certificate, request)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _operator.PostAsJsonAsync(route, new { currentAlias = "missing", alias = "new" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _operator.PostAsJsonAsync(route, new { currentAlias = request.currentAlias, alias = " " })).StatusCode);
        var collision = await _operator.PostAsJsonAsync(route, new { currentAlias = request.currentAlias, alias = "occupied" });
        Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
        Assert.Equal("node_alias_in_use", (await collision.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var changed = await _operator.PostAsJsonAsync(route, request);
        changed.EnsureSuccessStatusCode();
        var result = await changed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(node.GetProperty("nodeId").GetGuid(), result.GetProperty("nodeId").GetGuid());
        Assert.Equal(request.alias, result.GetProperty("alias").GetString());
        Assert.Equal(200, (await SendNodeAsync("/agent/v1/poll", certificate)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _operator.PostAsJsonAsync(route, new { currentAlias = request.alias, alias = request.alias })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _operator.PostAsJsonAsync(route, request)).StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FleetDbContext>();
            var audit = Assert.Single(await db.AuditEvents.Where(x => x.Action == "node_alias_changed").ToListAsync());
            Assert.Equal("operator", audit.Actor);
            Assert.Equal(node.GetProperty("nodeId").GetGuid(), audit.NodeId);
            Assert.Null(audit.CredentialId);
        }
        (await _operator.PostAsync($"/operator/v1/nodes/{node.GetProperty("nodeId").GetGuid()}/revoke", null)).EnsureSuccessStatusCode();
        var revoked = await _operator.PostAsJsonAsync(route, new { currentAlias = request.alias, alias = "reused" });
        Assert.Equal(HttpStatusCode.Conflict, revoked.StatusCode);
        Assert.Equal("node_revoked", (await revoked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Invalid_CSR_does_not_consume_token_and_errors_do_not_echo_secrets()
    {
        var tokenResponse = await _operator.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 });
        var token = (await tokenResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var result = await _operator.PostAsJsonAsync("/agent/v1/enroll", new { token, certificateRequestPem = "invalid-secret-body", nodeName = "valid-node", platform = "linux" });
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.DoesNotContain(token!, await result.Content.ReadAsStringAsync());
        Assert.DoesNotContain("invalid-secret-body", await result.Content.ReadAsStringAsync());
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        Assert.Equal(HttpStatusCode.OK, (await _operator.PostAsJsonAsync("/agent/v1/enroll", new { token, certificateRequestPem = csr, nodeName = "valid-node", platform = "linux" })).StatusCode);
    }

    private async Task<HttpContext> SendNodeAsync(string path, X509Certificate2? certificate, object? body = null, string method = "POST",
        string? capabilities = null, WebApplicationFactory<Program>? factory = null, string? protocol = null)
    {
        using var client = new HttpClient((factory ?? _factory).Server.CreateHandler(context =>
        {
            context.Connection.ClientCertificate = certificate;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
        }))
        { BaseAddress = new Uri("https://localhost") };
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (capabilities is not null) request.Headers.TryAddWithoutValidation("X-Fleet-Agent-Capabilities", capabilities);
        if (protocol is not null) request.Headers.TryAddWithoutValidation(AgentProtocolVersion.Header, protocol);
        using var response = await client.SendAsync(request);
        var result = new DefaultHttpContext();
        result.Response.StatusCode = (int)response.StatusCode;
        foreach (var header in response.Headers)
            result.Response.Headers[header.Key] = header.Value.ToArray();
        foreach (var header in response.Content.Headers)
            result.Response.Headers[header.Key] = header.Value.ToArray();
        result.Response.Body = new MemoryStream(await response.Content.ReadAsByteArrayAsync());
        return result;
    }

    private async Task<(NodeId NodeId, X509Certificate2 Certificate)> EnrollNode(string alias)
    {
        var authorization = await _operator.PostAsJsonAsync("/operator/v1/enrollment-tokens", new { expiresInSeconds = 900 });
        var token = (await authorization.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        using var anonymous = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var enrollment = await anonymous.PostAsJsonAsync("/agent/v1/enroll",
            new { token, certificateRequestPem = csr, nodeName = alias, platform = "linux" });
        enrollment.EnsureSuccessStatusCode();
        var issued = await enrollment.Content.ReadFromJsonAsync<JsonElement>();
        return (new(issued.GetProperty("nodeId").GetGuid()),
            X509Certificate2.CreateFromPem(issued.GetProperty("certificatePem").GetString()!));
    }

    // The issuer's clock: NodeCertificateIssuer.Issue reads it once per certificate it signs, so this counts the signed certificates.
    private sealed class SigningClock(TimeProvider inner) : TimeProvider
    {
        private int issued;
        public int Issued => Volatile.Read(ref issued);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public override DateTimeOffset GetUtcNow()
        {
            if (new StackTrace().GetFrames().Any(frame =>
                    frame.GetMethod() is { Name: nameof(NodeCertificateIssuer.Issue) } method && method.DeclaringType == typeof(NodeCertificateIssuer)))
                Interlocked.Increment(ref issued);
            return inner.GetUtcNow();
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private TimeSpan offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + offset;
        public void Advance(TimeSpan duration) => offset += duration;
    }

    public async Task DisposeAsync()
    {
        _operator?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        await _postgres.DisposeAsync();
        Directory.Delete(_directory, true);
    }
}
