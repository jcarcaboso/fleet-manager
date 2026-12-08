using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleet.Server.Persistence.Migrations;

/// <summary>
/// Stores Bundle content uncompressed out of line, so a chunked download's substring reads only the chunk instead of
/// decompressing the value from its start for every chunk. EF Core does not model column storage, so the snapshot is unchanged.
/// The setting applies to rows written after the migration; existing Bundles keep their storage until they are rewritten.
/// </summary>
[DbContext(typeof(FleetDbContext))]
[Migration("20261207200000_StoreBundleContentExternally")]
public sealed class StoreBundleContentExternally : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE bundles ALTER COLUMN \"Content\" SET STORAGE EXTERNAL;");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE bundles ALTER COLUMN \"Content\" SET STORAGE EXTENDED;");
}
