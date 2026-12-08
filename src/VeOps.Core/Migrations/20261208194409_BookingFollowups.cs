using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VeOps.Core.Migrations
{
    /// <inheritdoc />
    public partial class BookingFollowups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ExamToolsSessionAdopted",
                table: "BookingRequestSlots",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Slots that already have a session predate this column, so whether this app made the session or
            // only found it there is unknown. Unknown must mean "never delete", not "ours".
            migrationBuilder.Sql(
                "UPDATE BookingRequestSlots SET ExamToolsSessionAdopted = 1 WHERE ExamToolsSessionCreatedUtc IS NOT NULL;");

            migrationBuilder.AddColumn<DateTime>(
                name: "ExamToolsSessionClosedOutUtc",
                table: "BookingRequestSlots",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LeadUserId",
                table: "BookingRequestSlots",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SessionNote",
                table: "BookingRequestSlots",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TeamLocationId",
                table: "BookingRequestSlots",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TeamLocationId",
                table: "AvailabilityWindows",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TeamLocations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TeamId = table.Column<int>(type: "INTEGER", nullable: false),
                    ExamToolsLocationId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Address = table.Column<string>(type: "TEXT", nullable: true),
                    City = table.Column<string>(type: "TEXT", nullable: true),
                    State = table.Column<string>(type: "TEXT", nullable: true),
                    Zip = table.Column<string>(type: "TEXT", nullable: true),
                    GeoPointJson = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TeamLocations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TeamLocations_Teams_TeamId",
                        column: x => x.TeamId,
                        principalTable: "Teams",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BookingRequestSlots_LeadUserId",
                table: "BookingRequestSlots",
                column: "LeadUserId");

            migrationBuilder.CreateIndex(
                name: "IX_BookingRequestSlots_TeamLocationId",
                table: "BookingRequestSlots",
                column: "TeamLocationId");

            migrationBuilder.CreateIndex(
                name: "IX_AvailabilityWindows_TeamLocationId",
                table: "AvailabilityWindows",
                column: "TeamLocationId");

            migrationBuilder.CreateIndex(
                name: "IX_TeamLocations_TeamId_ExamToolsLocationId",
                table: "TeamLocations",
                columns: new[] { "TeamId", "ExamToolsLocationId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AvailabilityWindows_TeamLocations_TeamLocationId",
                table: "AvailabilityWindows",
                column: "TeamLocationId",
                principalTable: "TeamLocations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_BookingRequestSlots_AspNetUsers_LeadUserId",
                table: "BookingRequestSlots",
                column: "LeadUserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_BookingRequestSlots_TeamLocations_TeamLocationId",
                table: "BookingRequestSlots",
                column: "TeamLocationId",
                principalTable: "TeamLocations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AvailabilityWindows_TeamLocations_TeamLocationId",
                table: "AvailabilityWindows");

            migrationBuilder.DropForeignKey(
                name: "FK_BookingRequestSlots_AspNetUsers_LeadUserId",
                table: "BookingRequestSlots");

            migrationBuilder.DropForeignKey(
                name: "FK_BookingRequestSlots_TeamLocations_TeamLocationId",
                table: "BookingRequestSlots");

            migrationBuilder.DropTable(
                name: "TeamLocations");

            migrationBuilder.DropIndex(
                name: "IX_BookingRequestSlots_LeadUserId",
                table: "BookingRequestSlots");

            migrationBuilder.DropIndex(
                name: "IX_BookingRequestSlots_TeamLocationId",
                table: "BookingRequestSlots");

            migrationBuilder.DropIndex(
                name: "IX_AvailabilityWindows_TeamLocationId",
                table: "AvailabilityWindows");

            migrationBuilder.DropColumn(
                name: "ExamToolsSessionAdopted",
                table: "BookingRequestSlots");

            migrationBuilder.DropColumn(
                name: "ExamToolsSessionClosedOutUtc",
                table: "BookingRequestSlots");

            migrationBuilder.DropColumn(
                name: "LeadUserId",
                table: "BookingRequestSlots");

            migrationBuilder.DropColumn(
                name: "SessionNote",
                table: "BookingRequestSlots");

            migrationBuilder.DropColumn(
                name: "TeamLocationId",
                table: "BookingRequestSlots");

            migrationBuilder.DropColumn(
                name: "TeamLocationId",
                table: "AvailabilityWindows");
        }
    }
}
