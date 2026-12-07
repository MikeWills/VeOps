using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VeOps.Core.Migrations
{
    /// <inheritdoc />
    public partial class ArrlListingDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ArrlListingCity",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArrlListingContactCallSign",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArrlListingContactEmail",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArrlListingContactName",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArrlListingContactPhone",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArrlListingSponsor",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArrlListingState",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ArrlListingWalkInsAccepted",
                table: "Teams",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ArrlListingZip",
                table: "Teams",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ArrlListingCity",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ArrlListingContactCallSign",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ArrlListingContactEmail",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ArrlListingContactName",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ArrlListingContactPhone",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ArrlListingSponsor",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ArrlListingState",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ArrlListingWalkInsAccepted",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ArrlListingZip",
                table: "Teams");
        }
    }
}
