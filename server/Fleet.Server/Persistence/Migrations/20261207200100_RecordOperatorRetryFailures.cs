using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleet.Server.Persistence.Migrations;

/// <summary>Records how many failed Attempts an Assignment had at its last Operator retry, so the automatic AI-client retry
/// backoff starts again after it.</summary>
[DbContext(typeof(FleetDbContext))]
[Migration("20261207200100_RecordOperatorRetryFailures")]
public sealed class RecordOperatorRetryFailures : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<int>(
            name: "FailedAttemptsBeforeRetry",
            table: "assignments",
            type: "integer",
            nullable: false,
            defaultValue: 0);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "FailedAttemptsBeforeRetry", table: "assignments");
}
