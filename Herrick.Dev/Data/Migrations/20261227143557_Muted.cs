using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Herrick.Dev.Data.Migrations;

/// <summary>Alerts can be muted, and expenses are no longer added by hand.</summary>
public partial class _20261227143557_Muted : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ManualEntries");

        migrationBuilder.CreateTable(
            name: "MutedAlerts",
            columns: table => new
            {
                Key = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MutedAlerts", x => x.Key);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "MutedAlerts");

        migrationBuilder.CreateTable(
            name: "ManualEntries",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Amount = table.Column<decimal>(type: "TEXT", nullable: true),
                Currency = table.Column<string>(type: "TEXT", nullable: true),
                Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: true),
                Repeats = table.Column<string>(type: "TEXT", nullable: false),
                Url = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ManualEntries", x => x.Id);
            });
    }
}
