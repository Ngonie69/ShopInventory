using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddDailyPaymentCancelledSeen : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAlertedAtUtc",
                table: "DailyIncomingPayments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledSeenAtUtc",
                table: "DailyIncomingPayments",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CancelledAlertedAtUtc",
                table: "DailyIncomingPayments");

            migrationBuilder.DropColumn(
                name: "CancelledSeenAtUtc",
                table: "DailyIncomingPayments");
        }
    }
}
