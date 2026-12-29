using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddTransferRequestEditDueDateAndComments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProposedComments",
                table: "PendingTransferRequestEdits",
                type: "character varying(254)",
                maxLength: 254,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ProposedDueDate",
                table: "PendingTransferRequestEdits",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProposedComments",
                table: "PendingTransferRequestEdits");

            migrationBuilder.DropColumn(
                name: "ProposedDueDate",
                table: "PendingTransferRequestEdits");
        }
    }
}
