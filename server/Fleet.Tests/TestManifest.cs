namespace Fleet.Tests;

/// <summary>Manifest aliases for coordinator calls that do not test the alias reservation.</summary>
internal static class TestManifest
{
    /// <summary>A manifest that names no Node, so no alias is reserved.</summary>
    public static readonly IReadOnlySet<string> NoAliases = new HashSet<string>();
}
