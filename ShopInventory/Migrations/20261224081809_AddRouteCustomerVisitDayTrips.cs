using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddRouteCustomerVisitDayTrips : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RouteCustomerVisitDays_RouteCustomerId_DayOfWeek",
                table: "RouteCustomerVisitDays");

            migrationBuilder.AddColumn<int>(
                name: "WeekNumber",
                table: "RouteCustomerVisitDays",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RouteCustomerVisitDays_RouteCustomerId_DayOfWeek",
                table: "RouteCustomerVisitDays",
                columns: new[] { "RouteCustomerId", "DayOfWeek" },
                unique: true,
                filter: "\"WeekNumber\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RouteCustomerVisitDays_RouteCustomerId_DayOfWeek_WeekNumber",
                table: "RouteCustomerVisitDays",
                columns: new[] { "RouteCustomerId", "DayOfWeek", "WeekNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RouteCustomerVisitDays_RouteCustomerId_DayOfWeek",
                table: "RouteCustomerVisitDays");

            migrationBuilder.DropIndex(
                name: "IX_RouteCustomerVisitDays_RouteCustomerId_DayOfWeek_WeekNumber",
                table: "RouteCustomerVisitDays");

            migrationBuilder.DropColumn(
                name: "WeekNumber",
                table: "RouteCustomerVisitDays");

            migrationBuilder.CreateIndex(
                name: "IX_RouteCustomerVisitDays_RouteCustomerId_DayOfWeek",
                table: "RouteCustomerVisitDays",
                columns: new[] { "RouteCustomerId", "DayOfWeek" },
                unique: true);
        }
    }
}
