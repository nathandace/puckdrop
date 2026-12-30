using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PuckDrop.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWebhookPauses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WebhookPauses",
                columns: table => new
                {
                    TeamAbbrev = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    GameId = table.Column<int>(type: "INTEGER", nullable: true),
                    PausedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebhookPauses", x => x.TeamAbbrev);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WebhookPauses");
        }
    }
}
