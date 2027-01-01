using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Herrick.Dev.Data.Migrations;

/// <inheritdoc />
public partial class _20270101214837_ClosedCards : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ClosedCards",
            columns: table => new
            {
                Title = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ClosedCards", x => x.Title);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ClosedCards");
    }
}
