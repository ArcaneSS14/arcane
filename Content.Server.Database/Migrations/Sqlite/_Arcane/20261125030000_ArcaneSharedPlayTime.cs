// Arcane-Start
using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Content.Server.Database.Migrations.Sqlite;

[DbContext(typeof(SqliteServerDbContext))]
[Migration("20261125030000_ArcaneSharedPlayTime")]
public sealed class ArcaneSharedPlayTime : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "arcane_play_time_receipt",
            columns: table => new
            {
                operation_id = table.Column<Guid>(type: "TEXT", nullable: false),
                tracker = table.Column<string>(type: "TEXT", nullable: false),
                player_id = table.Column<Guid>(type: "TEXT", nullable: false),
                kind = table.Column<int>(type: "INTEGER", nullable: false),
                sequence = table.Column<long>(type: "INTEGER", nullable: false),
                value_ticks = table.Column<long>(type: "INTEGER", nullable: false),
            },
            constraints: table => table.PrimaryKey("PK_arcane_play_time_receipt", value => new { value.operation_id, value.tracker }));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Receipt history must remain paired with the totals when restoring a database.
        migrationBuilder.DropTable(name: "arcane_play_time_receipt");
    }
}
// Arcane-End
