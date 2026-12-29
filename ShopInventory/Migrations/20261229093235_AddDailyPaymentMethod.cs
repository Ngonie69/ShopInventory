using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddDailyPaymentMethod : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DailyIncomingPayments_CardCode_PaymentDate",
                table: "DailyIncomingPayments");

            migrationBuilder.AddColumn<string>(
                name: "Method",
                table: "DailyIncomingPayments",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_DailyIncomingPayments_CardCode_PaymentDate_Method",
                table: "DailyIncomingPayments",
                columns: new[] { "CardCode", "PaymentDate", "Method" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DailyIncomingPayments_CardCode_PaymentDate_Method",
                table: "DailyIncomingPayments");

            migrationBuilder.DropColumn(
                name: "Method",
                table: "DailyIncomingPayments");

            migrationBuilder.CreateIndex(
                name: "IX_DailyIncomingPayments_CardCode_PaymentDate",
                table: "DailyIncomingPayments",
                columns: new[] { "CardCode", "PaymentDate" },
                unique: true);
        }
    }
}
