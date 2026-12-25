using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Herrick.Dev.Data.Migrations;

/// <inheritdoc />
public partial class _20261225000214_RemoveRefreshToken : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "RefreshToken",
            table: "Connections");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "RefreshToken",
            table: "Connections",
            type: "TEXT",
            nullable: true);
    }
}
