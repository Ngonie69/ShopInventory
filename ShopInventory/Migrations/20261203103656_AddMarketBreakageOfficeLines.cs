using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddMarketBreakageOfficeLines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_MarketBreakageLines_ReportedQuantity_Positive",
                table: "MarketBreakageLines");

            migrationBuilder.AddColumn<string>(
                name: "AddedByName",
                table: "MarketBreakageLines",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AddedByUserId",
                table: "MarketBreakageLines",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_MarketBreakageLines_ReportedQuantity_Positive",
                table: "MarketBreakageLines",
                sql: "\"ReportedQuantity\" > 0 OR (\"ReportedQuantity\" = 0 AND \"AddedByUserId\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_MarketBreakageLines_ReportedQuantity_Positive",
                table: "MarketBreakageLines");

            migrationBuilder.DropColumn(
                name: "AddedByName",
                table: "MarketBreakageLines");

            migrationBuilder.DropColumn(
                name: "AddedByUserId",
                table: "MarketBreakageLines");

            migrationBuilder.AddCheckConstraint(
                name: "CK_MarketBreakageLines_ReportedQuantity_Positive",
                table: "MarketBreakageLines",
                sql: "\"ReportedQuantity\" > 0");
        }
    }
}
