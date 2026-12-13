using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleet.Server.Persistence.Migrations;

/// <summary>Drops the (WorkspaceId, LastContactAt) index on nodes. Every poll, Bundle download and report writes LastContactAt, and
/// an indexed column that changes on each write stops PostgreSQL from making that update a HOT update, so each one also wrote a
/// new entry into every index of nodes. Only the Operator issues query filters on the column, and it reads a few rows per Node.</summary>
[DbContext(typeof(FleetDbContext))]
[Migration("20261212120000_DropNodeLastContactIndex")]
public sealed class DropNodeLastContactIndex : Migration
{
    // CONCURRENTLY, outside the migration transaction, so Agents keep polling during an upgrade.
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS \"IX_nodes_WorkspaceId_LastContactAt\";", suppressTransaction: true);

    // Drop first: an interrupted CREATE INDEX CONCURRENTLY leaves an invalid index, which IF NOT EXISTS would keep.
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS \"IX_nodes_WorkspaceId_LastContactAt\";", suppressTransaction: true);
        migrationBuilder.Sql("CREATE INDEX CONCURRENTLY \"IX_nodes_WorkspaceId_LastContactAt\" ON nodes (\"WorkspaceId\", \"LastContactAt\");",
            suppressTransaction: true);
    }
}
