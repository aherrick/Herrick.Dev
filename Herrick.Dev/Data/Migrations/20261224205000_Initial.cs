using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Herrick.Dev.Data.Migrations;

/// <inheritdoc />
public partial class _20261224205000_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Connections",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Provider = table.Column<string>(type: "TEXT", nullable: true),
                AccountId = table.Column<string>(type: "TEXT", nullable: true),
                AccountName = table.Column<string>(type: "TEXT", nullable: true),
                Settings = table.Column<string>(type: "TEXT", nullable: true),
                SettingsMark = table.Column<string>(type: "TEXT", nullable: true),
                RefreshToken = table.Column<string>(type: "TEXT", nullable: true),
                Tracked = table.Column<string>(type: "TEXT", nullable: true),
                LowBalance = table.Column<decimal>(type: "TEXT", nullable: false),
                ConnectedAt = table.Column<long>(type: "INTEGER", nullable: false),
                DisconnectedAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Connections", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ManualEntries",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Name = table.Column<string>(type: "TEXT", nullable: true),
                Amount = table.Column<decimal>(type: "TEXT", nullable: true),
                Currency = table.Column<string>(type: "TEXT", nullable: true),
                Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                Repeats = table.Column<string>(type: "TEXT", nullable: false),
                Url = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ManualEntries", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Balances",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                ConnectionId = table.Column<int>(type: "INTEGER", nullable: false),
                At = table.Column<long>(type: "INTEGER", nullable: false),
                Amount = table.Column<decimal>(type: "TEXT", nullable: false),
                Currency = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Balances", x => x.Id);
                table.ForeignKey(
                    name: "FK_Balances_Connections_ConnectionId",
                    column: x => x.ConnectionId,
                    principalTable: "Connections",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "DailyCosts",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                ConnectionId = table.Column<int>(type: "INTEGER", nullable: false),
                Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                Item = table.Column<string>(type: "TEXT", nullable: true),
                Amount = table.Column<decimal>(type: "TEXT", nullable: false),
                Currency = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DailyCosts", x => x.Id);
                table.ForeignKey(
                    name: "FK_DailyCosts_Connections_ConnectionId",
                    column: x => x.ConnectionId,
                    principalTable: "Connections",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "ReleaseChanges",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                ConnectionId = table.Column<int>(type: "INTEGER", nullable: false),
                At = table.Column<long>(type: "INTEGER", nullable: false),
                App = table.Column<string>(type: "TEXT", nullable: true),
                Store = table.Column<string>(type: "TEXT", nullable: true),
                Live = table.Column<string>(type: "TEXT", nullable: true),
                Next = table.Column<string>(type: "TEXT", nullable: true),
                State = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ReleaseChanges", x => x.Id);
                table.ForeignKey(
                    name: "FK_ReleaseChanges_Connections_ConnectionId",
                    column: x => x.ConnectionId,
                    principalTable: "Connections",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Snapshot",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                ConnectionId = table.Column<int>(type: "INTEGER", nullable: false),
                Source = table.Column<string>(type: "TEXT", nullable: true),
                Data = table.Column<string>(type: "TEXT", nullable: true),
                SucceededAt = table.Column<long>(type: "INTEGER", nullable: true),
                AttemptedAt = table.Column<long>(type: "INTEGER", nullable: true),
                NextAttemptAt = table.Column<long>(type: "INTEGER", nullable: false),
                Problem = table.Column<string>(type: "TEXT", nullable: false),
                Error = table.Column<string>(type: "TEXT", nullable: true),
                Failures = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Snapshot", x => x.Id);
                table.ForeignKey(
                    name: "FK_Snapshot_Connections_ConnectionId",
                    column: x => x.ConnectionId,
                    principalTable: "Connections",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Balances_ConnectionId_At",
            table: "Balances",
            columns: new[] { "ConnectionId", "At" });

        migrationBuilder.CreateIndex(
            name: "IX_Connections_Provider_AccountId",
            table: "Connections",
            columns: new[] { "Provider", "AccountId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_DailyCosts_ConnectionId_Date",
            table: "DailyCosts",
            columns: new[] { "ConnectionId", "Date" });

        migrationBuilder.CreateIndex(
            name: "IX_ReleaseChanges_ConnectionId",
            table: "ReleaseChanges",
            column: "ConnectionId");

        migrationBuilder.CreateIndex(
            name: "IX_Snapshot_ConnectionId_Source",
            table: "Snapshot",
            columns: new[] { "ConnectionId", "Source" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Balances");

        migrationBuilder.DropTable(
            name: "DailyCosts");

        migrationBuilder.DropTable(
            name: "ManualEntries");

        migrationBuilder.DropTable(
            name: "ReleaseChanges");

        migrationBuilder.DropTable(
            name: "Snapshot");

        migrationBuilder.DropTable(
            name: "Connections");
    }
}
