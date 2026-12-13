namespace Fleet.Tests;

/// <summary>The role stores of one request scope share one coordination context, as the Server registers them.</summary>
public sealed class CoordinationScopeTests(OperatorApiFixture fixture) : IClassFixture<OperatorApiFixture>
{
    [Fact]
    public async Task Agent_requests_after_the_first_never_check_the_workspace_again()
    {
        // Enrollment ran in an earlier request scope of this host and checked the Workspace row.
        var node = await fixture.EnrollAsync("workspace-once-scope");
        var before = fixture.Commands.Count("FROM workspaces");

        // The authentication handler uses INodeCredentialLookup and the route IAgentProtocol, in a new scope. The host shares one
        // WorkspaceCheck between its scopes, so neither reads the row again.
        Assert.Equal(200, (await fixture.SendNodeAsync("/agent/v1/poll", node.Certificate)).Response.StatusCode);

        Assert.Equal(0, fixture.Commands.Count("FROM workspaces") - before);
    }
}
