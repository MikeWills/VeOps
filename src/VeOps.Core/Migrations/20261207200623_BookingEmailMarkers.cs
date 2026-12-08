using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VeOps.Core.Migrations
{
    /// <inheritdoc />
    public partial class BookingEmailMarkers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DecisionEmailSentUtc",
                table: "BookingRequests",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReceiptSentUtc",
                table: "BookingRequests",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StaffNoticeSentUtc",
                table: "BookingRequests",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DecisionEmailSentUtc",
                table: "BookingRequests");

            migrationBuilder.DropColumn(
                name: "ReceiptSentUtc",
                table: "BookingRequests");

            migrationBuilder.DropColumn(
                name: "StaffNoticeSentUtc",
                table: "BookingRequests");
        }
    }
}
