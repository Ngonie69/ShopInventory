using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddDesktopSaleReportDayIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Sales reports now read a till sale on the SAP posting day its till chose, if it chose one:
            // COALESCE("PostingDate", "DocDate") rather than DocDate (see DesktopSaleEntity.PostingDate).
            // IX_DesktopSales_DocDate cannot serve that expression, so it gets an index of its own, and the
            // expression here must stay exactly what EF writes for `sale.PostingDate ?? sale.DocDate` or the
            // planner will not match it. Concurrently and outside the migration transaction, as in
            // AddTillSaleAndFiscalLookupIndexes, so building it does not block the tills' writes.
            migrationBuilder.Sql("""
                CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_DesktopSales_ReportDay"
                ON "DesktopSales" ((COALESCE("PostingDate", "DocDate")));
                """, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS \"IX_DesktopSales_ReportDay\";", suppressTransaction: true);
        }
    }
}
