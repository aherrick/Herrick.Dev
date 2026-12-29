using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Herrick.Dev.Data.Migrations;

/// <summary>Alerts are dismissed instead of muted, and those that were muted count as dismissed.</summary>
public partial class _20261229144937_Dismissed : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameTable(
            name: "MutedAlerts",
            newName: "DismissedAlerts");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameTable(
            name: "DismissedAlerts",
            newName: "MutedAlerts");
    }
}
