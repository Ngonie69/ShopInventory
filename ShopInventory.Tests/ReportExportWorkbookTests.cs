using ClosedXML.Excel;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The export service has no seam to a database — it takes a report object and returns
/// workbook bytes — so these open what it produced and read the cells back.
/// </summary>
/// <remarks>
/// Two things are worth guarding. An empty report is the case that reaches production
/// first and the one that used to render as a bare header over a totals row of zeros.
/// And the difference between a date and its rendering, or a number and its rendering,
/// is invisible in a screenshot but decides whether the column can be sorted or summed.
/// </remarks>
public class ReportExportWorkbookTests
{
    private readonly ReportExportService _service = new();

    private static XLWorkbook Open(byte[] bytes) => new(new MemoryStream(bytes));

    private static readonly DateTime From = new(2026, 7, 1);
    private static readonly DateTime To = new(2026, 7, 31);

    public static TheoryData<string, Func<ReportExportService, byte[]>> EmptyReports() => new()
    {
        { "Sales Summary", s => s.ExportSalesSummaryToExcel(new SalesSummaryReport { FromDate = From, ToDate = To }) },
        { "Top Products", s => s.ExportTopProductsToExcel(new TopProductsReport { FromDate = From, ToDate = To }) },
        { "Stock Summary", s => s.ExportStockSummaryToExcel(new StockSummaryReport { ReportDate = To }) },
        { "Payment Summary", s => s.ExportPaymentSummaryToExcel(new PaymentSummaryReport { FromDate = From, ToDate = To }) },
        { "Top Customers", s => s.ExportTopCustomersToExcel(new TopCustomersReport { FromDate = From, ToDate = To }) },
        { "Low Stock", s => s.ExportLowStockAlertsToExcel(new LowStockAlertReport { ReportDate = To }) },
        { "Order Fulfillment", s => s.ExportOrderFulfillmentToExcel(new OrderFulfillmentReport { FromDate = From, ToDate = To }) },
        { "Credit Notes", s => s.ExportCreditNoteSummaryToExcel(new CreditNoteSummaryReport { FromDate = From, ToDate = To }) },
        { "Purchase Orders", s => s.ExportPurchaseOrderSummaryToExcel(new PurchaseOrderSummaryReport { FromDate = From, ToDate = To }) },
        { "Receivables Aging", s => s.ExportReceivablesAgingToExcel(new ReceivablesAgingReport { ReportDate = To }) },
        { "Profit Overview", s => s.ExportProfitOverviewToExcel(new ProfitOverviewReport { FromDate = From, ToDate = To }) },
        { "Slow Moving", s => s.ExportSlowMovingProductsToExcel(new SlowMovingProductsReport { FromDate = From, ToDate = To }) },
        { "Shop & Vending Sales", s => s.ExportDesktopSalesToExcel([], null, From, To) },
        { "Van Sales Invoices", s => s.ExportVanSalesInvoicesToExcel([], From, To) },
        { "Van Sales Credit Notes", s => s.ExportVanSalesCreditNotesToExcel([], From, To) },
        { "Local Stock", s => s.ExportLocalStockToExcel(new LocalStockResultDto { WarehouseCode = "01", SnapshotDate = To }) },
        { "Mobile Orders", s => s.ExportMobileOrdersToExcel([], "Mobile Orders") },
        { "Route Checklist", s => s.ExportRouteChecklistToExcel(new RouteChecklistExport(To, RouteChecklistMatch.OrderDate, "All routes", null, [], [], 0, order => order.Status.ToString())) },
        { "Shops", s => s.ExportShopsToExcel([]) },
        { "Market Breakages", s => s.ExportMarketBreakagesToExcel(new MarketBreakageExportDto { Status = "open", GeneratedAtUtc = To }) },
        { "G/L Ledger", s => s.ExportGLAccountLedgerToExcel(new GLAccountLedgerResponse { AccountCode = "701421", FromDate = From, ToDate = To, IsReconciled = true }) },
    };

    private static GLAccountLedgerResponse Ledger(Action<GLAccountLedgerResponse>? adjust = null)
    {
        var ledger = new GLAccountLedgerResponse
        {
            AccountCode = "701421",
            AccountName = "Ecocash -Kefalos Van Sales 9",
            Currency = "USD",
            FromDate = From,
            ToDate = To,
            OpeningBalance = 1452.20m,
            TotalDebits = 367.14m,
            ClosingBalance = 1819.34m,
            SapBalance = 1819.34m,
            ComputedBalanceToday = 1819.34m,
            IsReconciled = true,
            LineLimit = 2000,
            Lines =
            [
                new GLAccountLedgerLine
                {
                    Date = new DateTime(2026, 7, 3),
                    TransactionNumber = 872071,
                    OriginCode = "JE",
                    DocumentType = "Journal Entry",
                    DocumentNumber = "872071",
                    OffsetAccount = "VAN019",
                    Description = "Ecocash Bulawayo UPC",
                    CreatedBy = "915765",
                    Debit = 367.14m,
                    Balance = 1819.34m,
                },
            ],
        };

        adjust?.Invoke(ledger);
        return ledger;
    }

    [Theory]
    [MemberData(nameof(EmptyReports))]
    public void An_empty_report_still_produces_a_readable_workbook(string name, Func<ReportExportService, byte[]> export)
    {
        var bytes = export(_service);

        using var workbook = Open(bytes);

        Assert.NotEmpty(workbook.Worksheets);

        foreach (var sheet in workbook.Worksheets)
        {
            var text = string.Join("\n", sheet.CellsUsed().Select(c => c.GetFormattedString()));

            // The letterhead identifies the report even when there is nothing under it.
            Assert.Contains("KEFALOS CHEESE (PVT) LTD", text);
            Assert.Contains("CONFIDENTIAL", text);
            Assert.False(sheet.ShowGridLines, $"{name}/{sheet.Name} left the worksheet grid showing");
        }
    }

    [Fact]
    public void The_market_breakages_workbook_keeps_reported_beside_counted_and_leaves_uncounted_cells_empty()
    {
        var captured = new DateTime(2026, 9, 27, 6, 48, 0, DateTimeKind.Utc);
        var export = new MarketBreakageExportDto
        {
            GeneratedAtUtc = captured,
            TotalCount = 2,
            Totals = new MarketBreakageExportTotalsDto { Reports = 2, OpenReports = 1, Lines = 3, ReportedQuantity = 171m, CountedQuantity = 2m, TransferredQuantity = 2m },
            ByVan = [new MarketBreakageExportGroupDto { Code = "VAN002", Name = "Learnmore Zogara", Reports = 2, ReportedQuantity = 171m, CountedQuantity = 2m, TransferredQuantity = 2m }],
            ByProduct = [new MarketBreakageExportGroupDto { Code = "YOG144", Name = "6 Pack Vanilla Dairy Scoop Snack", Reports = 1, ReportedQuantity = 166m }],
            Reports =
            [
                new MarketBreakageDetailDto
                {
                    Id = 3, Status = MarketBreakageStatus.Pending, ReportedByName = "Learnmore Zogara", VanWarehouseCode = "VAN002",
                    CapturedAtUtc = captured,
                    Lines = [new MarketBreakageLineDto { Id = 1, ItemCode = "YOG144", ItemDescription = "6 Pack Vanilla Dairy Scoop Snack", Reason = "Damaged", ReportedQuantity = 166m }]
                },
                new MarketBreakageDetailDto
                {
                    Id = 2, Status = MarketBreakageStatus.Transferred, ReportedByName = "Learnmore Zogara", VanWarehouseCode = "VAN002",
                    CardCode = "SHOP01", CardName = "Corner Shop", CapturedAtUtc = captured.AddDays(-1), SapDocNum = 501,
                    Lines =
                    [
                        new MarketBreakageLineDto { Id = 2, ItemCode = "MILK500", ReportedQuantity = 3m, ConfirmedQuantity = 2m },
                        new MarketBreakageLineDto { Id = 3, ItemCode = "YOG250", ReportedQuantity = 2m, ConfirmedQuantity = 0m }
                    ]
                }
            ]
        };

        using var workbook = Open(_service.ExportMarketBreakagesToExcel(export));

        Assert.Equal(["Reports", "Lines", "By Van", "By Product"], workbook.Worksheets.Select(sheet => sheet.Name));

        var reports = workbook.Worksheet("Reports");
        var pendingRow = reports.CellsUsed().First(cell => cell.GetFormattedString() == "To count").Address.RowNumber;
        Assert.Equal(3, reports.Cell(pendingRow, 1).GetValue<int>());
        // Reported at is a real CAT timestamp, not text: 06:48 UTC is 08:48 in Harare.
        Assert.Equal(new DateTime(2026, 9, 27, 8, 48, 0), reports.Cell(pendingRow, 2).GetDateTime());
        Assert.Equal("In transit", reports.Cell(pendingRow, 6).GetString());
        Assert.Equal(166m, reports.Cell(pendingRow, 9).GetValue<decimal>());
        Assert.True(reports.Cell(pendingRow, 10).IsEmpty(), "an uncounted report's Counted must stay empty, not zero");
        Assert.True(reports.Cell(pendingRow, 11).IsEmpty());

        var doneRow = pendingRow + 1;
        Assert.Equal((5m, 2m, -3m), (reports.Cell(doneRow, 9).GetValue<decimal>(), reports.Cell(doneRow, 10).GetValue<decimal>(), reports.Cell(doneRow, 11).GetValue<decimal>()));
        Assert.Equal(501, reports.Cell(doneRow, 12).GetValue<int>());

        var lines = workbook.Worksheet("Lines");
        var yoghurt = lines.CellsUsed().First(cell => cell.GetString() == "YOG250").Address.RowNumber;
        Assert.Equal((2m, 0m, -2m), (lines.Cell(yoghurt, 10).GetValue<decimal>(), lines.Cell(yoghurt, 11).GetValue<decimal>(), lines.Cell(yoghurt, 12).GetValue<decimal>()));
        Assert.Equal("-2.00", lines.Cell(yoghurt, 12).GetFormattedString());

        var byVan = workbook.Worksheet("By Van");
        Assert.Contains(byVan.CellsUsed(), cell => cell.GetString() == "Learnmore Zogara");
    }

    [Fact]
    public void An_empty_table_says_so_rather_than_showing_a_bare_header()
    {
        var bytes = _service.ExportTopProductsToExcel(new TopProductsReport { FromDate = From, ToDate = To });

        using var workbook = Open(bytes);
        var sheet = workbook.Worksheet("Top Products");

        var text = string.Join("\n", sheet.CellsUsed().Select(c => c.GetFormattedString()));
        Assert.Contains("No products were sold in this period.", text);
    }

    [Fact]
    public void Dates_are_written_as_dates_not_as_their_rendering()
    {
        var report = new SalesSummaryReport
        {
            FromDate = From,
            ToDate = To,
            TotalInvoices = 2,
            DailySales =
            [
                new DailySales { Date = new DateTime(2026, 7, 2), InvoiceCount = 1, TotalSalesUSD = 100m },
                new DailySales { Date = new DateTime(2026, 7, 1), InvoiceCount = 1, TotalSalesUSD = 250m },
            ],
        };

        using var workbook = Open(_service.ExportSalesSummaryToExcel(report));
        var sheet = workbook.Worksheet("Daily Sales");

        var headerRow = sheet.CellsUsed().First(c => c.GetString() == "Date").Address.RowNumber;
        var firstDataCell = sheet.Cell(headerRow + 1, 1);

        Assert.Equal(XLDataType.DateTime, firstDataCell.DataType);
        Assert.Equal(new DateTime(2026, 7, 2), firstDataCell.GetDateTime());
    }

    /// <summary>
    /// The shop register's three judgement calls, read back out of the file.
    /// </summary>
    /// <remarks>
    /// A shop with no cost centre is correctly configured — SAP defaults one — so the
    /// cell says "None" rather than leaving a blank that reads as missing data. A shop
    /// that has never been edited has no <c>UpdatedAt</c>, and that cell *is* left blank,
    /// because a dash in a date column turns the whole column to text and stops it
    /// sorting. The two look like the same decision made twice and they are opposite
    /// ones, which is why both are pinned here.
    /// </remarks>
    [Fact]
    public void The_shop_register_says_None_for_a_missing_cost_centre_but_leaves_a_never_edited_date_blank()
    {
        var created = new DateTime(2026, 3, 4, 8, 30, 0, DateTimeKind.Utc);

        var shops = new List<ShopDto>
        {
            new()
            {
                Code = "MACHIPISA", Name = "Machipisa", BusinessPartnerCode = "SPA059 USD",
                WarehouseCode = "KEFMCH", CostCentreCode = null, IsActive = true,
                AssignedOperatorCount = 2, CreatedAt = created, UpdatedAt = null,
            },
            new()
            {
                Code = "KEFBYS", Name = "Bulawayo Sales Depot", BusinessPartnerCode = "CMT014",
                WarehouseCode = "KEFBYS", CostCentreCode = "BYO220", IsActive = false,
                AssignedOperatorCount = 0, CreatedAt = created, UpdatedAt = created.AddDays(9),
            },
        };

        using var workbook = Open(_service.ExportShopsToExcel(shops));
        var sheet = workbook.Worksheets.First();

        var headerRow = sheet.CellsUsed().First(c => c.GetString() == "Cost centre").Address.RowNumber;
        var first = headerRow + 1;

        Assert.Equal("MACHIPISA", sheet.Cell(first, 1).GetString());
        Assert.Equal("None", sheet.Cell(first, 5).GetString());
        Assert.Equal("Trading", sheet.Cell(first, 7).GetString());
        Assert.Equal(XLDataType.Number, sheet.Cell(first, 6).DataType);

        // Created is a real instant, so the column sorts; last-changed is empty, not dashed.
        Assert.Equal(XLDataType.DateTime, sheet.Cell(first, 8).DataType);
        Assert.True(sheet.Cell(first, 9).IsEmpty());

        Assert.Equal("BYO220", sheet.Cell(first + 1, 5).GetString());
        Assert.Equal("Closed", sheet.Cell(first + 1, 7).GetString());
        Assert.Equal(XLDataType.DateTime, sheet.Cell(first + 1, 9).DataType);
    }

    [Fact]
    public void Money_columns_name_their_own_currency_and_redden_negatives()
    {
        var report = new SalesSummaryReport
        {
            FromDate = From,
            ToDate = To,
            DailySales = [new DailySales { Date = From, InvoiceCount = 1, TotalSalesUSD = 10m, TotalSalesZIG = 20m }],
        };

        using var workbook = Open(_service.ExportSalesSummaryToExcel(report));
        var sheet = workbook.Worksheet("Daily Sales");

        var headerRow = sheet.CellsUsed().First(c => c.GetString() == "Date").Address.RowNumber;

        Assert.Contains("$", sheet.Cell(headerRow + 1, 3).Style.NumberFormat.Format);
        Assert.Contains("ZiG", sheet.Cell(headerRow + 1, 4).Style.NumberFormat.Format);
        Assert.Contains("[Red]", sheet.Cell(headerRow + 1, 3).Style.NumberFormat.Format);
    }

    [Fact]
    public void A_populated_table_carries_filter_dropdowns_and_a_total_that_follows_them()
    {
        var report = new TopProductsReport
        {
            FromDate = From,
            ToDate = To,
            TotalProductsSold = 3,
            TopProducts =
            [
                new TopProduct { Rank = 1, ItemCode = "CHE001", ItemName = "Feta 200g", TotalQuantitySold = 10, TimesOrdered = 3, TotalRevenueUSD = 90m },
                new TopProduct { Rank = 2, ItemCode = "CHE002", ItemName = "Halloumi 250g", TotalQuantitySold = 4, TimesOrdered = 2, TotalRevenueUSD = 48m },
            ],
        };

        using var workbook = Open(_service.ExportTopProductsToExcel(report));
        var sheet = workbook.Worksheet("Top Products");

        Assert.True(sheet.AutoFilter.IsEnabled, "the register has no filter dropdowns");

        var totalCell = sheet.CellsUsed().First(c => c.GetString() == "TOTAL");
        var revenueTotal = sheet.Cell(totalCell.Address.RowNumber, 6);

        // SUBTOTAL, not SUM: filtering the table has to move the total with it.
        Assert.Contains("SUBTOTAL(109", revenueTotal.FormulaA1);
    }

    [Fact]
    public void Every_sheet_is_set_up_to_print()
    {
        var report = new TopCustomersReport
        {
            FromDate = From,
            ToDate = To,
            TopCustomers = [new TopCustomer { Rank = 1, CardCode = "ABS006", CardName = "A Customer", InvoiceCount = 2, TotalPurchasesUSD = 400m }],
        };

        using var workbook = Open(_service.ExportTopCustomersToExcel(report));
        var sheet = workbook.Worksheet("Top Customers");

        Assert.Equal(XLPaperSize.A4Paper, sheet.PageSetup.PaperSize);
        Assert.True(sheet.PageSetup.FirstRowToRepeatAtTop > 0, "page 2 would print without column headings");
        // Read back as odd pages: a header saved for all pages round-trips through the
        // odd/even/first slots the file format actually has.
        Assert.Contains("KEFALOS", sheet.PageSetup.Header.Left.GetText(XLHFOccurrence.OddPages));
        Assert.Contains("Page", sheet.PageSetup.Footer.Right.GetText(XLHFOccurrence.OddPages));
    }

    /// <summary>
    /// Departure Compliance used to export a CSV: every figure text, rates as 0-100 strings, and rep
    /// notes that needed an apostrophe guard to stop a leading "=" running on open. The workbook keeps
    /// the CSV's column order, so a pivot rebuilt on it finds its columns where they were.
    /// </summary>
    [Fact]
    public void The_compliance_workbook_keeps_the_csv_columns_and_writes_figures_as_figures()
    {
        var day = new DepartureComplianceDay
        {
            UserId = Guid.NewGuid(),
            Username = "van010",
            FullName = "Tendai Moyo",
            TradingDate = new DateTime(2026, 10, 1),
            RouteName = "Guruve",
            HasDayRecord = true,
            IsClosed = true,
            PlannedCustomerCount = 8,
            TruckPlannedCustomerCount = 8,
            TruckCustomersVisited = 2,
            ProductiveCalls = 2,
            SystemCash = 40m,
            SystemTotalSales = 40m,
            Currency = "USD",
            DeclaredCash = 35m,
            Notes = "=HYPERLINK(\"http://example.invalid\",\"x\")",
            OtherCurrencySales = 1000m,
            OtherCurrencyCodes = "ZWG"
        };

        using var workbook = Open(_service.ExportDepartureComplianceToExcel(
            [new DepartureComplianceExportRow(day, "short declaration", string.Empty, string.Empty)],
            day.TradingDate,
            day.TradingDate));
        var sheet = workbook.Worksheet("Rep-days");

        var headers = sheet.Row(2).CellsUsed().Select(cell => cell.GetString()).ToList();
        Assert.Equal(56, headers.Count);
        Assert.Equal("Trading date", headers[0]);
        Assert.Equal("Notes", headers[38]);
        Assert.Equal(["Other currency takings", "Other currencies"], headers[^2..]);

        int Col(string name) => headers.IndexOf(name) + 1;

        Assert.Equal(XLDataType.DateTime, sheet.Cell(3, Col("Trading date")).DataType);
        Assert.Equal(40m, sheet.Cell(3, Col("Sales")).GetValue<decimal>());
        Assert.Equal(-5m, sheet.Cell(3, Col("Variance")).GetValue<decimal>());
        Assert.Equal(5m, sheet.Cell(3, Col("Shortfall")).GetValue<decimal>());
        Assert.True(sheet.Cell(3, Col("Overage")).IsEmpty(), "no overage is a blank, not a zero");
        Assert.Equal(0.25, sheet.Cell(3, Col("CCR")).GetValue<double>(), 3);
        Assert.Equal("0.0%", sheet.Cell(3, Col("CCR")).Style.NumberFormat.Format);
        Assert.Equal(1000m, sheet.Cell(3, Col("Other currency takings")).GetValue<decimal>());
        Assert.Equal("ZWG", sheet.Cell(3, Col("Other currencies")).GetString());

        // A note typed by a rep is text in the workbook, never a formula.
        var notes = sheet.Cell(3, Col("Notes"));
        Assert.False(notes.HasFormula);
        Assert.Equal(day.Notes, notes.GetString());

        Assert.True(sheet.AutoFilter.IsEnabled, "the rep-days have no filter dropdowns");
    }

    [Fact]
    public void An_empty_compliance_export_says_so()
    {
        using var workbook = Open(_service.ExportDepartureComplianceToExcel([], null, null));
        var text = string.Join(" | ", workbook.Worksheet("Rep-days").CellsUsed().Select(cell => cell.GetString()));

        Assert.Contains("No rep-days match", text);
    }

    [Fact]
    public void The_activity_workbook_writes_a_call_per_row_with_its_day_and_place_as_values()
    {
        var visit = new VanVisitDto
        {
            CustomerCode = "TUCK01",
            CustomerName = "+Tuck Shop",
            CheckInTime = new DateTime(2026, 10, 1, 6, 0, 0, DateTimeKind.Utc),
            CheckInLatitude = -17.829123,
            CheckInLongitude = 31.052456,
            DurationMinutes = 12.4,
            RouteName = "Guruve",
            TruckRegNo = "AEK 1234"
        };

        using var workbook = Open(_service.ExportVanActivityToExcel(
            [new VanActivityExportRow("Tendai Moyo", new DateTime(2026, 10, 1), visit, new DateTime(2026, 10, 1, 8, 0, 0), null, "GPS")],
            new DateTime(2026, 10, 1),
            new DateTime(2026, 10, 7)));
        var sheet = workbook.Worksheet("Calls");

        var headers = sheet.Row(2).CellsUsed().Select(cell => cell.GetString()).ToList();
        int Col(string name) => headers.IndexOf(name) + 1;

        Assert.Equal(16, headers.Count);
        Assert.Equal(XLDataType.DateTime, sheet.Cell(3, Col("Trading day")).DataType);
        Assert.Equal("08:00", sheet.Cell(3, Col("In CAT")).GetString());
        Assert.Equal("Open", sheet.Cell(3, Col("Out CAT")).GetString());
        Assert.Equal(12d, sheet.Cell(3, Col("Duration minutes")).GetValue<double>());
        Assert.Equal(-17.829123, sheet.Cell(3, Col("Latitude")).GetValue<double>(), 6);
        Assert.False(sheet.Cell(3, Col("Customer")).HasFormula);
        Assert.Equal("+Tuck Shop", sheet.Cell(3, Col("Customer")).GetString());
        Assert.True(sheet.AutoFilter.IsEnabled, "the calls have no filter dropdowns");
    }

    [Fact]
    public void The_workbook_carries_its_own_identity_in_the_file_properties()
    {
        using var workbook = Open(_service.ExportStockSummaryToExcel(new StockSummaryReport { ReportDate = To }));

        Assert.Equal("Stock Summary Report", workbook.Properties.Title);
        Assert.Equal("KEFALOS CHEESE (PVT) LTD", workbook.Properties.Company);
    }

    [Fact]
    public void Row_striping_does_not_paint_over_a_status_badge()
    {
        var report = new LowStockAlertReport
        {
            ReportDate = To,
            TotalAlerts = 2,
            CriticalCount = 1,
            WarningCount = 1,
            Items =
            [
                new ShopInventory.Web.Models.LowStockItem { ItemCode = "CHE001", ItemName = "Feta 200g", WarehouseCode = "01", AlertLevel = "Critical", CurrentStock = 0, ReorderLevel = 50, SuggestedReorderQty = 100 },
                new ShopInventory.Web.Models.LowStockItem { ItemCode = "CHE002", ItemName = "Halloumi 250g", WarehouseCode = "01", AlertLevel = "Warning", CurrentStock = 12, ReorderLevel = 40, SuggestedReorderQty = 60 },
            ],
        };

        using var workbook = Open(_service.ExportLowStockAlertsToExcel(report));
        var sheet = workbook.Worksheet("Low Stock Alerts");

        var critical = sheet.CellsUsed().First(c => c.GetString() == "CRITICAL");
        var warning = sheet.CellsUsed().First(c => c.GetString() == "WARNING");

        // Both badges keep their own fill; the stripe must not be the thing that shows.
        Assert.Equal(XLColor.FromHtml("#c62828"), critical.Style.Fill.BackgroundColor);
        Assert.Equal(XLColor.FromHtml("#fff3cd"), warning.Style.Fill.BackgroundColor);
    }

    /// <summary>
    /// A sale the till posted to SAP under a chosen day carries that day in its own column; Date stays
    /// the day it was sold, and an ordinary sale leaves the column blank.
    /// </summary>
    [Fact]
    public void A_chosen_sap_posting_date_has_its_own_column()
    {
        var chosen = From.AddDays(-2);
        var sales = new List<DesktopSaleDto>
        {
            new() { ExternalReferenceId = "R1", CardCode = "C1", DocDate = From, Currency = "USD", TotalAmount = 100m, PostingDate = chosen },
            new() { ExternalReferenceId = "R2", CardCode = "C1", DocDate = From, Currency = "USD", TotalAmount = 50m },
        };

        using var workbook = Open(_service.ExportDesktopSalesToExcel(sales, null, From, To));
        var sheet = workbook.Worksheet("Shop & Vending Sales");

        var header = sheet.CellsUsed().Single(c => c.GetString() == "SAP Posting Date");
        var backdated = sheet.CellsUsed().Single(c => c.GetString() == "R1").WorksheetRow();
        var ordinary = sheet.CellsUsed().Single(c => c.GetString() == "R2").WorksheetRow();

        Assert.Equal(chosen, backdated.Cell(header.Address.ColumnNumber).GetDateTime());
        Assert.Equal(From, backdated.Cell(1).GetDateTime());
        Assert.True(ordinary.Cell(header.Address.ColumnNumber).IsEmpty());
    }

    /// <summary>
    /// A credited sale keeps the amount it was rung up for and states what came off it, under which
    /// credit numbers, and what is left; a sale nothing was credited on leaves the two credit columns
    /// blank. The totals row nets the same way, so the workbook's Net of Credits column adds up.
    /// </summary>
    [Fact]
    public void A_credited_sale_states_what_was_credited_and_the_net_beside_what_was_sold()
    {
        var sales = new List<DesktopSaleDto>
        {
            new() { ExternalReferenceId = "R1", CardCode = "C1", DocDate = From, Currency = "USD", TotalAmount = 100m, AmountPaid = 100m, CreditedAmount = 25m, CreditNoteNumbers = ["CN1753", "55294"] },
            new() { ExternalReferenceId = "R2", CardCode = "C1", DocDate = From, Currency = "USD", TotalAmount = 50m, AmountPaid = 50m },
        };

        using var workbook = Open(_service.ExportDesktopSalesToExcel(sales, null, From, To));
        var sheet = workbook.Worksheet("Shop & Vending Sales");

        int Column(string header) => sheet.CellsUsed().Single(c => c.GetString() == header).Address.ColumnNumber;
        var credited = sheet.CellsUsed().Single(c => c.GetString() == "R1").WorksheetRow();
        var ordinary = sheet.CellsUsed().Single(c => c.GetString() == "R2").WorksheetRow();
        var totals = sheet.CellsUsed().Single(c => c.GetString().StartsWith("Total (", StringComparison.Ordinal)).WorksheetRow();

        Assert.Equal(100m, credited.Cell(Column("Amount")).GetValue<decimal>());
        Assert.Equal(25m, credited.Cell(Column("Credited")).GetValue<decimal>());
        Assert.Equal(75m, credited.Cell(Column("Net of Credits")).GetValue<decimal>());
        Assert.Equal("CN1753, 55294", credited.Cell(Column("Credit Notes")).GetString());
        Assert.Equal(100m, credited.Cell(Column("Paid")).GetValue<decimal>());

        Assert.True(ordinary.Cell(Column("Credited")).IsEmpty());
        Assert.True(ordinary.Cell(Column("Credit Notes")).IsEmpty());
        Assert.Equal(50m, ordinary.Cell(Column("Net of Credits")).GetValue<decimal>());

        Assert.Equal(150m, totals.Cell(Column("Amount")).GetValue<decimal>());
        Assert.Equal(25m, totals.Cell(Column("Credited")).GetValue<decimal>());
        Assert.Equal(125m, totals.Cell(Column("Net of Credits")).GetValue<decimal>());
        Assert.Equal(150m, totals.Cell(Column("Paid")).GetValue<decimal>());
    }

    /// <summary>
    /// The day's cards state what was credited and the net only on a day something was credited; on
    /// any other day the four cards stand as they did.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(25, true)]
    public void The_days_cards_state_credits_only_when_there_were_any(decimal creditedOnDay, bool stated)
    {
        var report = new EndOfDayReportDto
        {
            ReportDate = From, TotalSalesCount = 2, TotalSalesAmount = 150m, TotalVatAmount = 20m,
            TotalCreditedAmount = creditedOnDay, TotalNetOfCredits = 150m - creditedOnDay,
        };

        using var workbook = Open(_service.ExportDesktopSalesToExcel([], report, From, To));
        var labels = workbook.Worksheet("Shop & Vending Sales").CellsUsed().Select(c => c.GetString()).ToList();

        // The table has a "Credited" column either way; the card is the second cell so labelled.
        Assert.Equal(stated ? 2 : 1, labels.Count(label => label == "Credited"));
        Assert.Equal(stated ? 2 : 1, labels.Count(label => label == "Net of Credits"));
    }

    /// <summary>
    /// A day in USD and ZiG: a row of cards per currency, each naming it, and one totals row for ZiG
    /// however the till spelt it. The day's cards used to state one Total Amount adding the two together.
    /// </summary>
    [Fact]
    public void A_day_in_USD_and_ZiG_has_cards_and_a_totals_row_per_currency()
    {
        var sales = new List<DesktopSaleDto>
        {
            new() { ExternalReferenceId = "R1", CardCode = "COR007", DocDate = From, Currency = "USD", TotalAmount = 100m, AmountPaid = 100m },
            new() { ExternalReferenceId = "R2", CardCode = "COR013", DocDate = From, Currency = "ZWG", TotalAmount = 3000m, AmountPaid = 3000m },
            new() { ExternalReferenceId = "R3", CardCode = "MAC013", DocDate = From, Currency = "ZiG", TotalAmount = 1500m, AmountPaid = 1500m },
        };
        var report = new EndOfDayReportDto
        {
            ReportDate = From, TotalSalesCount = 3, TotalSalesAmount = 4600m, TotalVatAmount = 616m,
            CurrencyTotals =
            [
                new() { Currency = "USD", SalesCount = 1, TotalSalesAmount = 100m, TotalVatAmount = 13.42m },
                new() { Currency = "ZIG", SalesCount = 2, TotalSalesAmount = 4500m, TotalVatAmount = 603.90m, TotalCreditedAmount = 500m, TotalNetOfCredits = 4000m },
            ],
        };

        using var workbook = Open(_service.ExportDesktopSalesToExcel(sales, report, From, To));
        var sheet = workbook.Worksheet("Shop & Vending Sales");
        decimal Card(string label) =>
            sheet.Cell(sheet.CellsUsed().Single(c => c.GetString() == label).Address.RowNumber - 1,
                sheet.CellsUsed().Single(c => c.GetString() == label).Address.ColumnNumber).GetValue<decimal>();

        Assert.Equal(100m, Card("Total Amount USD"));
        Assert.Equal(4500m, Card("Total Amount ZiG"));
        Assert.Equal(500m, Card("Credited ZiG"));
        Assert.DoesNotContain(sheet.CellsUsed(), c => c.GetString() is "Total Amount" or "Credited USD");
        Assert.DoesNotContain(sheet.CellsUsed(), c => c.DataType == XLDataType.Number && c.GetValue<decimal>() == 4600m);

        // One ZiG totals row for "ZWG" and "ZiG" alike.
        var totalRows = sheet.CellsUsed().Where(c => c.GetString().StartsWith("Total (", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, totalRows.Count);
    }

    /// <summary>
    /// Van Sales Orders exports the invoice each order became, as the page resolved it from SAP, and the
    /// status the page shows beside it. The invoice is a number, and blank on an order not yet invoiced.
    /// </summary>
    [Fact]
    public void Mobile_orders_carry_the_invoice_each_order_became()
    {
        var orders = new List<SalesOrderDto>
        {
            new() { Id = 55, OrderNumber = "SO-0055", CardCode = "VAN013", OrderDate = From, Status = SalesOrderStatus.Approved, Currency = "USD", DocTotal = 302.11m, SAPDocNum = 83425, IsSynced = true },
            new() { Id = 51, OrderNumber = "SO-0051", CardCode = "VAN013", OrderDate = From, Status = SalesOrderStatus.Approved, Currency = "USD", DocTotal = 12m, SAPDocNum = 83424, IsSynced = true },
        };
        var fromSap = new Dictionary<int, int> { [55] = 120007 };

        using var workbook = Open(_service.ExportMobileOrdersToExcel(
            orders,
            "Van Sales Orders",
            order => fromSap.TryGetValue(order.Id, out var docNum) ? docNum : null,
            order => fromSap.ContainsKey(order.Id) ? "Invoiced" : order.Status.ToString()));
        var sheet = workbook.Worksheet("Van Sales Orders");

        var invoiceColumn = sheet.CellsUsed().Single(c => c.GetString() == "Invoice #").Address.ColumnNumber;
        var statusColumn = sheet.CellsUsed().Single(c => c.GetString() == "Status").Address.ColumnNumber;
        var invoiced = sheet.CellsUsed().Single(c => c.GetString() == "SO-0055").WorksheetRow();
        var open = sheet.CellsUsed().Single(c => c.GetString() == "SO-0051").WorksheetRow();

        Assert.Equal(120007, invoiced.Cell(invoiceColumn).GetDouble());
        Assert.Equal("Invoiced", invoiced.Cell(statusColumn).GetString());
        Assert.True(open.Cell(invoiceColumn).IsEmpty());
        Assert.Equal("Approved", open.Cell(statusColumn).GetString());
    }

    /// <summary>Without the page's answers, an order converted here still names its invoice.</summary>
    [Fact]
    public void A_mobile_order_converted_here_names_its_invoice_on_its_own()
    {
        var orders = new List<SalesOrderDto>
        {
            new() { Id = 48, OrderNumber = "SO-0048", CardCode = "VAN008", OrderDate = From, Status = SalesOrderStatus.Fulfilled, Currency = "USD", DocTotal = 195.16m, SAPDocNum = 83421, InvoiceSapDocNum = 120003, IsSynced = true },
        };

        using var workbook = Open(_service.ExportMobileOrdersToExcel(orders, "Mobile Orders"));
        var sheet = workbook.Worksheet("Mobile Orders");

        var invoiceColumn = sheet.CellsUsed().Single(c => c.GetString() == "Invoice #").Address.ColumnNumber;
        var row = sheet.CellsUsed().Single(c => c.GetString() == "SO-0048").WorksheetRow();

        Assert.Equal(120003, row.Cell(invoiceColumn).GetDouble());
    }

    [Fact]
    public void A_mixed_currency_register_totals_each_currency_separately()
    {
        var sales = new List<DesktopSaleDto>
        {
            new() { ExternalReferenceId = "R1", CardCode = "C1", DocDate = From, Currency = "USD", TotalAmount = 100m },
            new() { ExternalReferenceId = "R2", CardCode = "C2", DocDate = From, Currency = "ZWG", TotalAmount = 5000m },
        };

        using var workbook = Open(_service.ExportDesktopSalesToExcel(sales, null, From, To));
        var sheet = workbook.Worksheet("Shop & Vending Sales");

        var totals = sheet.CellsUsed()
            .Where(c => c.GetString().StartsWith("Total (", StringComparison.Ordinal))
            .ToList();

        // One per currency, never a single sum across both.
        Assert.Equal(2, totals.Count);
    }

    /// <summary>
    /// The van invoice workbook totals each currency on its own row, keeps the amount a number, and says
    /// which rows carry no VAT — an online sale from before receipts were stored holds only its net figure.
    /// </summary>
    [Fact]
    public void Van_sales_invoices_total_per_currency_and_mark_net_only_rows()
    {
        var rows = new List<VanSalesInvoiceRowModel>
        {
            new() { Reference = "KVS-1", Channel = "Online", TradingDate = From, Currency = "USD", Amount = 115.50m, VatAmount = 15.50m, AmountIncludesVat = true, State = VanSalesDocumentState.Complete },
            new() { Reference = "KVS-2", SaleNumber = "INV102", Channel = "Online", TradingDate = From, Currency = "USD", Amount = 100m, AmountIncludesVat = false, State = VanSalesDocumentState.NeedsAttention, Problem = "SAP refused it" },
            new() { Reference = "KVS-3", Channel = "Offline", TradingDate = To, Currency = "ZWG", Amount = 5000m, AmountIncludesVat = true, State = VanSalesDocumentState.AwaitingSap },
        };

        using var workbook = Open(_service.ExportVanSalesInvoicesToExcel(rows, From, To, "Online only"));
        var sheet = workbook.Worksheet("Invoices");

        var header = sheet.CellsUsed().First(c => c.GetString() == "Van Order").Address.RowNumber;
        Assert.Equal("Invoice No.", sheet.Cell(header, 2).GetString());
        // KVS-1 has no sale number: an old online sale, so the cell is blank rather than a repeat of the reference.
        Assert.Equal("", sheet.Row(header + 1).Cell(2).GetString());
        var net = sheet.Row(header + 2);
        Assert.Equal("INV102", net.Cell(2).GetString());
        Assert.Equal("KVS-2", net.Cell(3).GetString());
        Assert.Equal(100m, net.Cell(11).GetValue<decimal>());
        Assert.Equal("No", net.Cell(13).GetString());
        Assert.Equal("Needs attention", net.Cell(16).GetString());

        var totals = sheet.CellsUsed().Where(c => c.GetString().StartsWith("Total (", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, totals.Count);
        var usd = totals.Single(c => c.Worksheet.Cell(c.Address.RowNumber, 10).GetString() == "USD");
        Assert.Equal(215.50m, sheet.Cell(usd.Address.RowNumber, 11).GetValue<decimal>());
        Assert.Contains(sheet.CellsUsed(), c => c.GetString().Contains("Online only"));
    }

    /// <summary>A cancelled memo is listed, and is not in the credited total.</summary>
    [Fact]
    public void Van_sales_credit_notes_leave_cancelled_memos_out_of_the_total()
    {
        var rows = new List<VanSalesCreditNoteRowModel>
        {
            new() { Number = "40211", Origin = "SAP", Date = From, Currency = "USD", Amount = 42m, State = VanSalesDocumentState.Complete,
                    CreditedInvoices = [new() { Reference = "KVS-1", SapDocNum = 86412 }] },
            new() { Number = "40180", Origin = "SAP", Date = From, Currency = "USD", Amount = 58.20m, IsCancelled = true, State = VanSalesDocumentState.NotFiscalised },
        };

        using var workbook = Open(_service.ExportVanSalesCreditNotesToExcel(rows, From, To));
        var sheet = workbook.Worksheet("Credit Notes");

        Assert.Contains(sheet.CellsUsed(), c => c.GetString() == "40180");
        Assert.Contains(sheet.CellsUsed(), c => c.GetString() == "86412");
        var total = sheet.CellsUsed().Single(c => c.GetString().StartsWith("Total (", StringComparison.Ordinal));
        Assert.Equal("Total (1)", total.GetString());
        Assert.Equal(42m, sheet.Cell(total.Address.RowNumber, 10).GetValue<decimal>());
    }

    [Fact]
    public void A_ledger_carries_the_balance_its_running_column_starts_from()
    {
        using var workbook = Open(_service.ExportGLAccountLedgerToExcel(Ledger()));
        var sheet = workbook.Worksheet("Ledger");

        var headerRow = sheet.CellsUsed().First(c => c.GetString() == "Balance").Address.RowNumber;
        var broughtForward = sheet.Cell(headerRow + 1, 12);

        Assert.Contains("Opening balance brought forward", sheet.Cell(headerRow + 1, 7).GetString());
        Assert.Equal(1452.20m, broughtForward.GetValue<decimal>());

        // No dropdowns: sorting or filtering a running balance leaves every figure in it wrong
        // while the sheet still looks sound.
        Assert.False(sheet.AutoFilter.IsEnabled, "the ledger offers to sort its running balance away");
    }

    [Fact]
    public void A_ledger_writes_document_numbers_as_numbers_but_not_at_the_cost_of_the_code()
    {
        var ledger = Ledger(l =>
        {
            var line = l.Lines[0];
            l.Lines =
            [
                line,
                // SAP's originating-document number is a varchar. A leading zero is part of the
                // code, so this one has to stay text however much it looks like a number.
                new GLAccountLedgerLine { Date = line.Date, DocumentNumber = "0041", OriginCode = "IN", DocumentType = "A/R Invoice", Balance = 1819.34m },
                new GLAccountLedgerLine { Date = line.Date, DocumentNumber = "JE/2026/07", OriginCode = "JE", DocumentType = "Journal Entry", Balance = 1819.34m },
            ];
        });

        using var workbook = Open(_service.ExportGLAccountLedgerToExcel(ledger));
        var sheet = workbook.Worksheet("Ledger");

        var headerRow = sheet.CellsUsed().First(c => c.GetString() == "Balance").Address.RowNumber;
        var firstLine = headerRow + 2; // the brought-forward row sits between the header and the lines

        // A number, so Excel stops flagging the column and the code still reads as itself.
        Assert.Equal(XLDataType.Number, sheet.Cell(firstLine, 2).DataType);
        Assert.Equal("872071", sheet.Cell(firstLine, 2).GetFormattedString());
        Assert.Equal(XLDataType.Number, sheet.Cell(firstLine, 8).DataType);

        Assert.Equal(XLDataType.Text, sheet.Cell(firstLine + 1, 2).DataType);
        Assert.Equal("0041", sheet.Cell(firstLine + 1, 2).GetString());
        Assert.Equal(XLDataType.Text, sheet.Cell(firstLine + 2, 2).DataType);
        Assert.Equal("JE/2026/07", sheet.Cell(firstLine + 2, 2).GetString());

        // Converted or not, the column reads down one edge.
        Assert.Equal(XLAlignmentHorizontalValues.Left, sheet.Cell(firstLine, 2).Style.Alignment.Horizontal);
        Assert.Equal(XLAlignmentHorizontalValues.Left, sheet.Cell(firstLine + 1, 2).Style.Alignment.Horizontal);
    }

    [Fact]
    public void A_ledger_that_disagrees_with_SAP_says_so_in_the_sheet()
    {
        var ledger = Ledger(l =>
        {
            l.SapBalance = 1820.51m;
            l.ReconciliationDifference = 1.17m;
        });

        using var workbook = Open(_service.ExportGLAccountLedgerToExcel(ledger));
        var sheet = workbook.Worksheet("Ledger");

        var text = string.Join("\n", sheet.CellsUsed().Select(c => c.GetFormattedString()));
        Assert.Contains("These figures do not agree with SAP", text);
        Assert.Contains("1.17", text);

        // And the agreeing case states its verdict too, or the two are indistinguishable.
        using var agreeing = Open(_service.ExportGLAccountLedgerToExcel(Ledger()));
        var agreeingText = string.Join("\n", agreeing.Worksheet("Ledger").CellsUsed().Select(c => c.GetFormattedString()));
        Assert.Contains("Agrees with SAP", agreeingText);
    }

    [Fact]
    public void A_ledger_period_with_no_postings_says_so_rather_than_stopping_at_the_opening_balance()
    {
        var ledger = Ledger(l =>
        {
            l.Lines = [];
            l.TotalDebits = 0;
            l.ClosingBalance = l.OpeningBalance;
        });

        using var workbook = Open(_service.ExportGLAccountLedgerToExcel(ledger));
        var sheet = workbook.Worksheet("Ledger");

        var text = string.Join("\n", sheet.CellsUsed().Select(c => c.GetFormattedString()));
        Assert.Contains("Nothing was posted to this account", text);
    }

    // ── Van attendance ──────────────────────────────────────────────────────
    //
    // The workbook is what leaves the building: it is what the Export button downloads and what the
    // "Send to supervisors" email attaches. So the two measures the screen leads on — the route and
    // the on-site share — have to survive the trip, and the unavailable share has to stay
    // unavailable rather than becoming a zero somewhere between the page and the cell.

    [Fact]
    public void The_van_attendance_workbook_carries_the_route_and_the_on_site_share()
    {
        using var workbook = Open(_service.ExportVanAttendanceReportToExcel(VanReport(), From, To));
        var text = string.Join("\n", workbook.Worksheet("Overview").CellsUsed()
            .Select(c => c.GetFormattedString()));

        Assert.Contains("Guruve", text);
        // Four hours with customers inside an eight-hour day.
        Assert.Contains("50%", text);
    }

    /// <summary>
    /// A rep whose day never closed has no time on the clock, so no share. The cell has to say so
    /// with the same em dash the page uses — 0% would read as a rep who visited nobody, which is an
    /// accusation rather than a gap in the data.
    /// </summary>
    [Fact]
    public void A_rep_with_no_clock_gets_an_em_dash_rather_than_zero_percent()
    {
        var report = VanReport();
        var rep = report.RepSummaries[0];
        rep.TotalMinutes = 0;
        rep.Days[0].TotalMinutes = 0;
        rep.Days[0].LastCheckOut = null;
        rep.Days[0].OpenCalls = 1;

        using var workbook = Open(_service.ExportVanAttendanceReportToExcel(report, From, To));
        var sheet = workbook.Worksheet("Overview");

        var header = sheet.CellsUsed().First(c => c.GetString() == "On-Site Share").Address;
        var cell = sheet.Cell(header.RowNumber + 1, header.ColumnNumber);

        Assert.Equal("—", cell.GetFormattedString());
    }

    /// <summary>Every rep gets a sheet, and Excel's name rules are not broken by getting there.</summary>
    [Fact]
    public void Each_rep_gets_their_own_sheet()
    {
        using var workbook = Open(_service.ExportVanAttendanceReportToExcel(VanReport(), From, To));

        Assert.Equal(["Overview", "Tendai Moyo"], workbook.Worksheets.Select(sheet => sheet.Name));
    }

    private static VanVisitReportResponse VanReport()
    {
        var day = new DateTime(2026, 7, 15);
        var first = new DateTime(2026, 7, 15, 05, 00, 0, DateTimeKind.Utc);

        return new VanVisitReportResponse
        {
            FromDate = From,
            ToDate = To,
            TotalCalls = 3,
            CompletedCalls = 3,
            TotalHours = 4,
            AverageCallMinutes = 80,
            TradingDays = 1,
            RepSummaries =
            [
                new VanVisitReportRepSummary
                {
                    UserId = Guid.NewGuid(),
                    Username = "van-rep",
                    FullName = "Tendai Moyo",
                    RouteCode = "GRV",
                    RouteName = "Guruve",
                    TotalCalls = 3,
                    CompletedCalls = 3,
                    DistinctCustomers = 3,
                    TradingDays = 1,
                    TotalMinutes = 240,
                    AverageMinutesPerCall = 80,
                    Days =
                    [
                        new VanVisitReportDaySummary
                        {
                            Date = day,
                            CallCount = 3,
                            DistinctCustomers = 3,
                            TotalMinutes = 240,
                            FirstCheckIn = first,
                            LastCheckOut = first.AddHours(8),
                            RouteCode = "GRV",
                            RouteName = "Guruve"
                        }
                    ],
                    Customers =
                    [
                        new VanVisitReportCustomerSummary
                        {
                            CustomerCode = "SHOP1", CustomerName = "Avondale Corner Shop",
                            CallCount = 3, TotalMinutes = 240
                        }
                    ]
                }
            ]
        };
    }
}
