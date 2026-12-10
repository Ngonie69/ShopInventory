using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddSalesOrderSapPostRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SapPostRequestedAt",
                table: "SalesOrders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SapPostRequestedByUserId",
                table: "SalesOrders",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SalesOrders_SapPostRequestedAt",
                table: "SalesOrders",
                column: "SapPostRequestedAt",
                filter: "\"SapPostRequestedAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SalesOrders_SapPostRequestedAt",
                table: "SalesOrders");

            migrationBuilder.DropColumn(
                name: "SapPostRequestedAt",
                table: "SalesOrders");

            migrationBuilder.DropColumn(
                name: "SapPostRequestedByUserId",
                table: "SalesOrders");
        }
    }
}
