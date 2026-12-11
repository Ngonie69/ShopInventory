using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddTillStockWriteOffRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DecidedAtUtc",
                table: "StockWriteOffs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecidedByName",
                table: "StockWriteOffs",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DecidedByUserId",
                table: "StockWriteOffs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecisionRemarks",
                table: "StockWriteOffs",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "DocDate",
                table: "StockWriteOffs",
                type: "date",
                nullable: true);

            // Every write-off before this one was counted and posted on the Web, so they are all "Web".
            // DocDate stays null on them: it was sent to SAP and never kept, and guessing would be worse.
            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "StockWriteOffs",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Web");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DecidedAtUtc",
                table: "StockWriteOffs");

            migrationBuilder.DropColumn(
                name: "DecidedByName",
                table: "StockWriteOffs");

            migrationBuilder.DropColumn(
                name: "DecidedByUserId",
                table: "StockWriteOffs");

            migrationBuilder.DropColumn(
                name: "DecisionRemarks",
                table: "StockWriteOffs");

            migrationBuilder.DropColumn(
                name: "DocDate",
                table: "StockWriteOffs");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "StockWriteOffs");
        }
    }
}
