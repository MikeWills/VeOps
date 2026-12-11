using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VeOps.Core.Migrations
{
    /// <inheritdoc />
    public partial class DropRecurringSessionRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RecurringSessionOccurrences");

            migrationBuilder.DropTable(
                name: "RecurringSessionRules");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RecurringSessionRules",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TeamId = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DaysAhead = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 60),
                    DurationMinutes = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 90),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Ordinal = table.Column<int>(type: "INTEGER", nullable: false),
                    StartMinuteOfDay = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1110),
                    Weekday = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecurringSessionRules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RecurringSessionRules_Teams_TeamId",
                        column: x => x.TeamId,
                        principalTable: "Teams",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RecurringSessionOccurrences",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    RuleId = table.Column<int>(type: "INTEGER", nullable: false),
                    Adopted = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    StartUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecurringSessionOccurrences", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RecurringSessionOccurrences_RecurringSessionRules_RuleId",
                        column: x => x.RuleId,
                        principalTable: "RecurringSessionRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RecurringSessionOccurrences_RuleId_StartUtc",
                table: "RecurringSessionOccurrences",
                columns: new[] { "RuleId", "StartUtc" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RecurringSessionRules_TeamId",
                table: "RecurringSessionRules",
                column: "TeamId");
        }
    }
}
