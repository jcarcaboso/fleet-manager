namespace Fleet.Tests;

/// <summary>The role stores of one request scope share one coordination context, as the Server registers them.</summary>
public sealed class CoordinationScopeTests(OperatorApiFixture fixture) : IClassFixture<OperatorApiFixture>
{
    [Fact]
    public async Task An_agent_request_checks_the_workspace_once_across_authentication_and_the_route()
    {
        var node = await fixture.EnrollAsync("workspace-once-scope");
        var before = fixture.Commands.Count("FROM workspaces");

        // The authentication handler uses INodeCredentialLookup and the route IAgentProtocol: two stores, one scope.
        Assert.Equal(200, (await fixture.SendNodeAsync("/agent/v1/poll", node.Certificate)).Response.StatusCode);

        Assert.Equal(1, fixture.Commands.Count("FROM workspaces") - before);
    }
}
