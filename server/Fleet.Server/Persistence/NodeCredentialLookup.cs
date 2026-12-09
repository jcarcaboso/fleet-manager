using Fleet.Core.Coordination;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Server.Persistence;

// Node certificate lookup (INodeCredentialLookup) for Node authentication.
internal sealed class NodeCredentialLookup(CoordinationContext context) : CoordinationStore(context), INodeCredentialLookup
{
    public async Task<NodeAuthentication?> FindActiveNodeByCertificateAsync(string certificateSha256, CancellationToken cancellationToken = default, bool allowExpired = false)
    {
        await EnsureWorkspace(cancellationToken);
        ValidateSha256(certificateSha256, "certificate_sha256");
        var now = clock.GetUtcNow();
        // allowExpired (credential renewal) admits a credential only within the renewal grace after its NotAfter.
        var notAfter = allowExpired ? now - options.RenewalGrace : now;
        var found = await (from credential in db.Credentials
                           join node in db.Nodes on credential.NodeId equals node.Id
                           where credential.CertificateSha256 == certificateSha256 && credential.RevokedAt == null &&
                                 credential.NotBefore <= now && credential.NotAfter > notAfter && node.RevokedAt == null &&
                                 node.WorkspaceId == options.WorkspaceId.Value
                           select new { credential.Id, NodeId = node.Id }).SingleOrDefaultAsync(cancellationToken);
        return found is null ? null : new(new(found.NodeId), new(found.Id), certificateSha256);
    }
}
