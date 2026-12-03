using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class SetNullDocumentUserLinksOnUserDelete : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DocumentAttachments_Users_UploadedByUserId",
                table: "DocumentAttachments");

            migrationBuilder.DropForeignKey(
                name: "FK_DocumentHistory_Users_GeneratedByUserId",
                table: "DocumentHistory");

            migrationBuilder.DropForeignKey(
                name: "FK_DocumentSignatures_Users_UserId",
                table: "DocumentSignatures");

            migrationBuilder.DropForeignKey(
                name: "FK_DocumentTemplates_Users_CreatedByUserId",
                table: "DocumentTemplates");

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentAttachments_Users_UploadedByUserId",
                table: "DocumentAttachments",
                column: "UploadedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentHistory_Users_GeneratedByUserId",
                table: "DocumentHistory",
                column: "GeneratedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentSignatures_Users_UserId",
                table: "DocumentSignatures",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentTemplates_Users_CreatedByUserId",
                table: "DocumentTemplates",
                column: "CreatedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DocumentAttachments_Users_UploadedByUserId",
                table: "DocumentAttachments");

            migrationBuilder.DropForeignKey(
                name: "FK_DocumentHistory_Users_GeneratedByUserId",
                table: "DocumentHistory");

            migrationBuilder.DropForeignKey(
                name: "FK_DocumentSignatures_Users_UserId",
                table: "DocumentSignatures");

            migrationBuilder.DropForeignKey(
                name: "FK_DocumentTemplates_Users_CreatedByUserId",
                table: "DocumentTemplates");

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentAttachments_Users_UploadedByUserId",
                table: "DocumentAttachments",
                column: "UploadedByUserId",
                principalTable: "Users",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentHistory_Users_GeneratedByUserId",
                table: "DocumentHistory",
                column: "GeneratedByUserId",
                principalTable: "Users",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentSignatures_Users_UserId",
                table: "DocumentSignatures",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentTemplates_Users_CreatedByUserId",
                table: "DocumentTemplates",
                column: "CreatedByUserId",
                principalTable: "Users",
                principalColumn: "Id");
        }
    }
}
