using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Herrick.Dev.Data.Migrations;

/// <summary>What the user has seen is kept, to tell what's new.</summary>
public partial class _20261230080229_Seen : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SeenAlerts",
            columns: table => new
            {
                Key = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SeenAlerts", x => x.Key);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SeenAlerts");
    }
}
