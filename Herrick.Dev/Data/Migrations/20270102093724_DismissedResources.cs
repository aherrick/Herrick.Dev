using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Herrick.Dev.Data.Migrations;

/// <inheritdoc />
public partial class _20270102093724_DismissedResources : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DismissedResources",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                Urgency = table.Column<string>(type: "TEXT", nullable: false),
                Reasons = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DismissedResources", x => x.Id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DismissedResources");
    }
}
