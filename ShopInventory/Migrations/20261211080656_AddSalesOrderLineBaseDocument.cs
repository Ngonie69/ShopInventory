using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddSalesOrderLineBaseDocument : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BaseEntry",
                table: "SalesOrderLines",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BaseLine",
                table: "SalesOrderLines",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BaseType",
                table: "SalesOrderLines",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BaseEntry",
                table: "SalesOrderLines");

            migrationBuilder.DropColumn(
                name: "BaseLine",
                table: "SalesOrderLines");

            migrationBuilder.DropColumn(
                name: "BaseType",
                table: "SalesOrderLines");
        }
    }
}
