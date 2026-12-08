namespace Fleet.Server.Http;

/// <summary>
/// The per-address rate-limit policies. They are separate buckets, so Nodes behind one address renewing together cannot lock an
/// Operator out of signing in.
/// </summary>
public static class RateLimitPolicies
{
    /// <summary>Node enrollment and credential renewal.</summary>
    public const string Enrollment = "enrollment";

    /// <summary>Dashboard sign-in and password changes.</summary>
    public const string SignIn = "sign-in";
}
