using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddDesktopCreditNoteTillRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DecidedAtUtc",
                table: "DesktopCreditNotes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecidedByName",
                table: "DesktopCreditNotes",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DecidedByUserId",
                table: "DesktopCreditNotes",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecisionNote",
                table: "DesktopCreditNotes",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestedByName",
                table: "DesktopCreditNotes",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DecidedAtUtc",
                table: "DesktopCreditNotes");

            migrationBuilder.DropColumn(
                name: "DecidedByName",
                table: "DesktopCreditNotes");

            migrationBuilder.DropColumn(
                name: "DecidedByUserId",
                table: "DesktopCreditNotes");

            migrationBuilder.DropColumn(
                name: "DecisionNote",
                table: "DesktopCreditNotes");

            migrationBuilder.DropColumn(
                name: "RequestedByName",
                table: "DesktopCreditNotes");
        }
    }
}
