using Fleet.Server.Hosting;
using Fleet.Server.Persistence;
using Fleet.Server.Security;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.AddFleetServer();
builder.WebHost.ConfigureKestrel((context, options) =>
{
    options.AddServerHeader = false;
    options.Limits.MaxConcurrentConnections = 256;
    options.Limits.MaxConcurrentUpgradedConnections = 0;
    options.Limits.MaxRequestBodySize = 16 * 1024;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
    options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
    options.ConfigureHttpsDefaults(https =>
    {
        // Kestrel keeps the certificate it loaded for a listener from ASPNETCORE_URLS, so a renewed one must come through the selector.
        var renewal = options.ApplicationServices.GetRequiredService<TlsCertificateRenewal>();
        if (renewal.ManagesServerCertificate) https.ServerCertificateSelector = (_, _) => renewal.ServerCertificate;
        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
        https.ClientCertificateValidation = (certificate, _, _) =>
        {
            // Admit expired certificates for renewal; HTTP authentication enforces endpoint-specific validity.
            return options.ApplicationServices.GetRequiredService<NodeCertificateIssuer>().ValidateChain(certificate, allowExpired: true);
        };
    });
});
var app = builder.Build();

if (args.Contains("--migrate", StringComparer.Ordinal))
{
    using var scope = app.Services.CreateScope();
    var database = scope.ServiceProvider.GetRequiredService<FleetDbContext>().Database;
    // Index builds on populated tables can outlast the 15-second request timeout.
    database.SetCommandTimeout(TimeSpan.FromMinutes(30));
    await database.MigrateAsync();
    return;
}

// Validate the issuing key and certificate before accepting any connections.
_ = app.Services.GetRequiredService<NodeCertificateIssuer>();
// Before the listener binds: an expired certificate file must never be served.
app.Services.GetRequiredService<TlsCertificateRenewal>().Initialize();
ListenerPolicy.Validate(app.Configuration, app.Services.GetRequiredService<IOptions<FleetOptions>>().Value.AllowLoopbackHttp);

await app.EnsureInitialOperatorAccountAsync();
app.UseFleetServer();
app.MapFleetServer();
await app.RunAsync();

public partial class Program;
