using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddDesktopSaleClosedAsNotSale : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ClosedAsNotSaleAtUtc",
                table: "DesktopSales",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClosedAsNotSaleBy",
                table: "DesktopSales",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClosedAsNotSaleReason",
                table: "DesktopSales",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClosedAsNotSaleAtUtc",
                table: "DesktopSales");

            migrationBuilder.DropColumn(
                name: "ClosedAsNotSaleBy",
                table: "DesktopSales");

            migrationBuilder.DropColumn(
                name: "ClosedAsNotSaleReason",
                table: "DesktopSales");
        }
    }
}
