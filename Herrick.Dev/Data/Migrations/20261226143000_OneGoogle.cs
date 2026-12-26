using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Herrick.Dev.Data.Migrations;

/// <summary>Google Play and Google Cloud became one provider. Where both were connected, Google Play's connection stays.</summary>
public partial class _20261226143000_OneGoogle : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DELETE FROM Connections WHERE Provider = 'googlecloud' AND AccountId IN (SELECT AccountId FROM Connections WHERE Provider = 'googleplay');
        UPDATE Connections SET Provider = 'google' WHERE Provider IN ('googleplay', 'googlecloud');
        """);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("UPDATE Connections SET Provider = 'googleplay' WHERE Provider = 'google';");
}
