using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class MarkQueueSignedVanSalesSigned : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Online van sales the invoice queue signed before it learned to say so on the sale row: the
            // receipt went onto the queue entry only, and the row went on saying Failed and "needs
            // reconciliation" - INV48178 on 2026-12-17, receipt 32007 and SAP invoice 838338. The queue
            // entry's receipt is the sale's: its external reference is the receipt's fiscal identity. A row
            // that already records a receipt is left alone, and a value the entry lacks is not blanked.
            migrationBuilder.Sql("""
                UPDATE "DesktopSales" AS sale
                SET "FiscalizationStatus" = 1,
                    "FiscalisedAtUtc" = COALESCE(sale."FiscalisedAtUtc", queue."ProcessedAt", now()),
                    "FiscalizationRequiresReconciliation" = false,
                    "FiscalReceiptNumber" = queue."FiscalReceiptNumber",
                    "FiscalDeviceNumber" = COALESCE(queue."FiscalDeviceNumber", sale."FiscalDeviceNumber"),
                    "FiscalQRCode" = COALESCE(queue."FiscalQrCode", sale."FiscalQRCode"),
                    "FiscalVerificationCode" = COALESCE(queue."FiscalVerificationCode", sale."FiscalVerificationCode"),
                    "FiscalDayNo" = COALESCE(queue."FiscalDayNo", sale."FiscalDayNo"),
                    "FiscalError" = NULL
                FROM (
                    SELECT DISTINCT ON ("ExternalReference")
                        "ExternalReference", "FiscalReceiptNumber", "FiscalDeviceNumber", "FiscalQrCode",
                        "FiscalVerificationCode", "FiscalDayNo", "ProcessedAt"
                    FROM "InvoiceQueue"
                    WHERE COALESCE("FiscalReceiptNumber", '') <> ''
                    ORDER BY "ExternalReference", "Id" DESC
                ) AS queue
                WHERE sale."ExternalReferenceId" = queue."ExternalReference"
                  AND sale."SourceSystem" = 'KefalosVanSalesOnline'
                  AND sale."FiscalizationStatus" <> 1
                  AND COALESCE(sale."FiscalReceiptNumber", '') = '';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: those sales are signed, and putting "not signed" back on them would be false.
        }
    }
}
