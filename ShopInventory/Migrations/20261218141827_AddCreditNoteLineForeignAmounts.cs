using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddCreditNoteLineForeignAmounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "LineTotalFc",
                table: "SapCreditNoteLineSnapshots",
                type: "numeric(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "VatSumFc",
                table: "SapCreditNoteLineSnapshots",
                type: "numeric(18,2)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LineTotalFc",
                table: "SapCreditNoteLineSnapshots");

            migrationBuilder.DropColumn(
                name: "VatSumFc",
                table: "SapCreditNoteLineSnapshots");
        }
    }
}
