using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Proxyarr.Dedupe.Db.Migrations;

/// <inheritdoc />
public partial class _20261217232249_SabnzbdStaging : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CompletedOriginals",
            table: "Jobs",
            type: "TEXT",
            nullable: true
        );

        migrationBuilder.AddColumn<bool>(
            name: "DeleteAcknowledged",
            table: "Jobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: false
        );

        migrationBuilder.AddColumn<string>(
            name: "DeleteParameters",
            table: "Jobs",
            type: "TEXT",
            nullable: true
        );

        migrationBuilder.AddColumn<int>(
            name: "Generation",
            table: "Jobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0
        );

        migrationBuilder.AddColumn<int>(
            name: "UpstreamDeleteState",
            table: "Jobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0
        );

        migrationBuilder.AddColumn<int>(
            name: "Attempt",
            table: "Claims",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0
        );

        migrationBuilder.AddColumn<DateTime>(
            name: "ReleasedAt",
            table: "Claims",
            type: "TEXT",
            nullable: true
        );

        migrationBuilder.CreateTable(
            name: "StagingInstallations",
            columns: table => new
            {
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Identity = table.Column<string>(type: "TEXT", nullable: false),
                Owner = table.Column<string>(type: "TEXT", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StagingInstallations", x => x.Name);
            }
        );

        migrationBuilder.CreateTable(
            name: "StagingViews",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                JobId = table.Column<int>(type: "INTEGER", nullable: false),
                Generation = table.Column<int>(type: "INTEGER", nullable: false),
                Instance = table.Column<string>(type: "TEXT", nullable: false),
                Attempt = table.Column<int>(type: "INTEGER", nullable: false),
                UpstreamName = table.Column<string>(type: "TEXT", nullable: false),
                RelativePath = table.Column<string>(type: "TEXT", nullable: false),
                Source = table.Column<string>(type: "TEXT", nullable: false),
                StorageSuffix = table.Column<string>(type: "TEXT", nullable: false),
                Manifest = table.Column<string>(type: "TEXT", nullable: false),
                State = table.Column<int>(type: "INTEGER", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StagingViews", x => x.Id);
                table.ForeignKey(
                    name: "FK_StagingViews_Jobs_JobId",
                    column: x => x.JobId,
                    principalTable: "Jobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateIndex(
            name: "IX_StagingViews_JobId_Generation_Instance_Attempt",
            table: "StagingViews",
            columns: new[] { "JobId", "Generation", "Instance", "Attempt" },
            unique: true
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "StagingInstallations");

        migrationBuilder.DropTable(name: "StagingViews");

        migrationBuilder.DropColumn(name: "CompletedOriginals", table: "Jobs");

        migrationBuilder.DropColumn(name: "DeleteAcknowledged", table: "Jobs");

        migrationBuilder.DropColumn(name: "DeleteParameters", table: "Jobs");

        migrationBuilder.DropColumn(name: "Generation", table: "Jobs");

        migrationBuilder.DropColumn(name: "UpstreamDeleteState", table: "Jobs");

        migrationBuilder.DropColumn(name: "Attempt", table: "Claims");

        migrationBuilder.DropColumn(name: "ReleasedAt", table: "Claims");
    }
}
