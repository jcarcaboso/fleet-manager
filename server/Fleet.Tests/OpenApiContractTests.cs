using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Fleet.Tests;

/// <summary>
/// The Operator OpenAPI document the Server publishes at <c>/openapi/operator.json</c> is committed as
/// <c>contracts/operator/openapi.json</c>; the dashboard generates its API types from that file. This test keeps the two equal.
/// </summary>
public sealed class OpenApiContractTests
{
    /// <summary>Set to <c>1</c> to write the Server's current document to the committed file instead of comparing.</summary>
    public const string UpdateVariable = "FLEET_UPDATE_OPENAPI";
    private const string Token = "test-only-openapi-token-with-at-least-32-characters";

    [Fact]
    public async Task Operator_document_matches_the_committed_contract()
    {
        var actual = await ReadOperatorDocumentAsync();
        var path = Path.Combine(RepositoryRoot(), "contracts", "operator", "openapi.json");
        var text = actual.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            await File.WriteAllTextAsync(path, text);
            return;
        }
        var committed = File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
        Assert.True(committed.ReplaceLineEndings("\n") == text, $"""
            The Operator OpenAPI document no longer matches contracts/operator/openapi.json.
            If the change is intended, regenerate the contract and the dashboard types:
              {UpdateVariable}=1 dotnet test Fleet.slnx --filter FullyQualifiedName~OpenApiContractTests
              cd dashboard && npm run gen:api
            """);
    }

    private static async Task<JsonNode> ReadOperatorDocumentAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fleet-openapi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Fleet test issuer", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            var certificatePath = Path.Combine(directory, "ca.pem");
            var keyPath = Path.Combine(directory, "ca.key");
            await File.WriteAllTextAsync(certificatePath, certificate.ExportCertificatePem());
            await File.WriteAllTextAsync(keyPath, key.ExportPkcs8PrivateKeyPem());
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            // The document is built from endpoint metadata only, so the host needs no database: nothing here opens a connection.
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Fleet"] = "Host=127.0.0.1;Port=1;Database=fleet;Username=fleet;Password=unused;Timeout=1",
                    ["Fleet:WorkspaceId"] = "ecf620df-4637-490d-95b3-a9f81ca4c353",
                    ["Fleet:OperatorTokenSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Token))),
                    ["Fleet:IssuerCertificatePath"] = certificatePath,
                    ["Fleet:IssuerKeyPath"] = keyPath,
                    ["Fleet:PublicUrl"] = "https://localhost",
                    ["Source:Remote"] = "",
                    ["urls"] = "https://localhost:7443"
                })));
            using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
            using var response = await client.GetAsync("/openapi/operator.json");
            Assert.True(response.IsSuccessStatusCode, $"GET /openapi/operator.json: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            // The request's own address; not part of the contract.
            document.Remove("servers");
            return document;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string RepositoryRoot([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));
}
