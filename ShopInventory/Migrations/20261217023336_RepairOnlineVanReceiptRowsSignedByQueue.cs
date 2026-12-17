using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class RepairOnlineVanReceiptRowsSignedByQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Data only. Until OnlineVanReceiptRow existed, an online van sale the invoice queue signed (after
            // a person's Retry on an entry parked because the device could not say whether it signed) kept
            // its receipt on the queue entry alone. Its receipt row went on reading Pending or Failed, and
            // "unresolved" where the device had been unclear, so every reader of the row still counted a
            // signed, invoiced sale as unsigned. INV48178 (receipt 32007, SAP #838338, 17 December 2026) is
            // the case that showed it.
            //
            // This copies the receipt across exactly as OnlineVanReceiptRow.AdoptQueueReceipt now does in
            // code: only onto an online receipt row (SourceSystem KefalosVanSalesOnline) that is not already
            // signed (FiscalizationStatus 1 = Success), from the most recent queue entry under the same
            // reference that holds a receipt and was not cancelled (Status 5). A row that is already signed
            // keeps its own receipt. Running it again changes nothing.
            migrationBuilder.Sql("""
                UPDATE "DesktopSales" AS s
                SET "FiscalizationStatus" = 1,
                    "FiscalisedAtUtc" = COALESCE(q."ProcessedAt", now()),
                    "FiscalizationRequiresReconciliation" = false,
                    "FiscalError" = NULL,
                    "FiscalReceiptNumber" = q."FiscalReceiptNumber",
                    "FiscalDeviceNumber" = COALESCE(q."FiscalDeviceNumber", s."FiscalDeviceNumber"),
                    "FiscalQRCode" = COALESCE(q."FiscalQrCode", s."FiscalQRCode"),
                    "FiscalVerificationCode" = COALESCE(q."FiscalVerificationCode", s."FiscalVerificationCode"),
                    "FiscalDayNo" = COALESCE(q."FiscalDayNo", s."FiscalDayNo")
                FROM (
                    SELECT DISTINCT ON ("ExternalReference")
                        "ExternalReference", "FiscalReceiptNumber", "FiscalDeviceNumber", "FiscalQrCode",
                        "FiscalVerificationCode", "FiscalDayNo", "ProcessedAt"
                    FROM "InvoiceQueue"
                    WHERE "FiscalReceiptNumber" IS NOT NULL
                      AND btrim("FiscalReceiptNumber") <> ''
                      AND "Status" <> 5
                    ORDER BY "ExternalReference", "Id" DESC
                ) AS q
                WHERE s."ExternalReferenceId" = q."ExternalReference"
                  AND s."SourceSystem" = 'KefalosVanSalesOnline'
                  AND s."FiscalizationStatus" <> 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: the rows now say what the device and the queue already recorded, and putting
            // "unresolved" back would only make signed sales look unsigned again.
        }
    }
}
