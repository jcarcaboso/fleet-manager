using Fleet.Core.Coordination;
using System.ComponentModel.DataAnnotations;

namespace Fleet.Server.Security;

public sealed class FleetOptions
{
    public Guid WorkspaceId { get; set; }
    public string OperatorTokenSha256 { get; set; } = "";
    public string OperatorName { get; set; } = "operator";
    public Dictionary<string, string> Operators { get; set; } = [];
    // Optional per-Operator scope: read, operate or admin. An Operator without an entry is admin.
    public Dictionary<string, string> OperatorScopes { get; set; } = [];
    // The password of the initial dashboard account, used only while the Workspace has no account. Empty makes the Server generate
    // a one-time password and log it once. The account must change it at its first sign-in.
    public string InitialOperatorPassword { get; set; } = "";
    [Required] public string IssuerCertificatePath { get; set; } = "";
    [Required] public string IssuerKeyPath { get; set; } = "";
    [Range(1, 30)] public int CertificateLifetimeDays { get; set; } = 7;
    // An expired Node certificate may renew for this many days after its NotAfter; after that the Node must enroll again.
    [Range(0, 365)] public int CertificateRenewalGraceDays { get; set; } = 90;
    // TLS certificates the issuer signed for the Server and the dashboard are replaced when less than RenewBeforeDays remain.
    [Range(2, 397)] public int TlsCertificateLifetimeDays { get; set; } = 90;
    [Range(1, 396)] public int TlsCertificateRenewBeforeDays { get; set; } = 30;
    [Range(10, 86400)] public int TlsCertificateCheckSeconds { get; set; } = 3600;
    // The directory holding dashboard.pem and dashboard.key. Empty leaves the dashboard's certificate alone.
    public string DashboardCertificateDirectory { get; set; } = "";
    [Range(30, 600)] public int EnrollmentDeliverySeconds { get; set; } = 120;
    [Range(10, 3600)] public int PollIntervalSeconds { get; set; } = 60;
    [Range(60, 86400)] public int StaleAfterSeconds { get; set; } = 300;
    public bool AllowLoopbackHttp { get; set; }
    // Empty disables the browser dashboard. Never derive enrollment origins from Host headers.
    public string PublicUrl { get; set; } = "";
    // The separate dashboard's HTTPS origin. Empty means the dashboard API is not served and CORS is off.
    public string DashboardOrigin { get; set; } = "";
    // A dashboard session ends after this many minutes without a request; each request renews it (sliding). Default 8 hours.
    [Range(1, 43200)] public int DashboardSessionIdleMinutes { get; set; } = 480;
    // A dashboard session ends this many hours after sign-in, whatever the activity. Default 24 hours, at most 30 days.
    [Range(1, 720)] public int DashboardSessionMaxLifetimeHours { get; set; } = 24;
    public string EnrollmentCaCertificatePath { get; set; } = "";
    // Optional deployment setting. The manifest never contains this credential.
    public string CliProxyApiKey { get; set; } = "";
    // The CLIProxy base URLs the key may be sent to. When set, fleet.yml may name only these, the Server sends the key nowhere else,
    // and the credential route refuses a Node assigned another endpoint. An Agent that saved the key earlier still uses it with an
    // Assignment published before the allowlist, until an accepted source replaces that Assignment. Empty keeps the old behaviour
    // (any cliproxy.base-url) and logs a warning at startup.
    public string[] CliProxyAllowedBaseUrls { get; set; } = [];
    [Range(10, 2592000)] public int CliProxySyncIntervalSeconds { get; set; } = 604800;

    public bool HasValidPublicUrl() => PublicUrl.Length == 0 ||
        (Uri.TryCreate(PublicUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
         uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" &&
         uri.Query.Length == 0 && uri.Fragment.Length == 0);

    public bool HasValidDashboardOrigin() => DashboardOrigin.Length == 0 ||
        (DashboardOrigin.Length <= 200 && Uri.TryCreate(DashboardOrigin, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
         uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" &&
         uri.Query.Length == 0 && uri.Fragment.Length == 0 && !DashboardOrigin.Contains('?') && !DashboardOrigin.Contains('#'));

    public bool HasValidInitialOperatorPassword() => InitialOperatorPassword.Length == 0 ||
        (InitialOperatorPassword.Length is >= OperatorAccountStore.MinimumPasswordLength and <= OperatorAccountStore.MaximumPasswordLength &&
         !string.IsNullOrWhiteSpace(InitialOperatorPassword));

    /// <summary>The normalized <see cref="CliProxyAllowedBaseUrls"/>, or null when none is configured.</summary>
    public IReadOnlySet<string>? CliProxyAllowlist() => CliProxyRules.Allowlist(CliProxyAllowedBaseUrls);

    public bool HasValidCliProxyAllowedBaseUrls()
    {
        if (CliProxyAllowedBaseUrls.Length > 20) return false;
        try { _ = CliProxyAllowlist(); return true; }
        catch (FormatException) { return false; }
    }

    public bool HasValidCliProxyApiKey() => CliProxyApiKey.Length <= 4_096 &&
        CliProxyApiKey.All(character => character is >= '!' and <= '~');

    public IEnumerable<KeyValuePair<string, string>> OperatorCredentials()
    {
        foreach (var item in Operators) yield return item;
        if (!string.IsNullOrEmpty(OperatorTokenSha256)) yield return new(OperatorName, OperatorTokenSha256);
    }

    public OperatorScope ScopeOf(string operatorName) =>
        OperatorScopes.TryGetValue(operatorName, out var value) && OperatorScopeNames.TryParse(value, out var scope)
            ? scope : OperatorScope.Admin;

    public bool HasValidOperatorScopes() => OperatorScopes.Values.All(value => OperatorScopeNames.TryParse(value, out _));

    public bool HasValidOperators()
    {
        var credentials = OperatorCredentials().ToArray();
        return credentials.Length is > 0 and <= 100 && credentials.All(x =>
            x.Key.Length is > 0 and <= 128 && x.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
            x.Value.Length == 64 && x.Value.All(Uri.IsHexDigit)) &&
            credentials.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() == credentials.Length &&
            credentials.Select(x => x.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count() == credentials.Length;
    }
}

/// <summary>Operator rights. Each scope includes the ones before it.</summary>
public enum OperatorScope { Read = 0, Operate = 1, Admin = 2 }

public static class OperatorScopeNames
{
    public const string ClaimType = "fleet:operator-scope";

    public static string Name(this OperatorScope scope) => scope.ToString().ToLowerInvariant();

    public static bool TryParse(string? value, out OperatorScope scope)
    {
        switch (value)
        {
            case "read": scope = OperatorScope.Read; return true;
            case "operate": scope = OperatorScope.Operate; return true;
            case "admin": scope = OperatorScope.Admin; return true;
            default: scope = OperatorScope.Admin; return false;
        }
    }
}
