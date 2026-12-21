using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Pods;
using ShopInventory.Data;
using ShopInventory.Services;

namespace ShopInventory.Tests;

public sealed class PodExclusionTests
{
    [Theory]
    [InlineData("Tinashe M - Staff Loan", true)]
    [InlineData("STAFF LOAN ACCOUNT", true)]
    [InlineData("staff loans", true)]
    [InlineData("Staffordshire Loan Co", false)]
    [InlineData("Regular customer", false)]
    [InlineData(null, false)]
    public void Staff_loan_business_partner_names_are_excluded(string? cardName, bool expected) =>
        Assert.Equal(expected, PodExclusions.IsExcludedCardName(cardName));

    [Theory]
    [InlineData("C001", "Regular customer", false)]
    [InlineData("CIS006", "Regular customer", true)]
    [InlineData("C001", "Chipo N - Staff Loan", true)]
    public void Either_an_excluded_card_code_or_an_excluded_name_excludes_the_invoice(
        string cardCode,
        string cardName,
        bool expected) =>
        Assert.Equal(expected, PodExclusions.IsExcluded(cardCode, cardName));

    [Fact]
    public void Exclusion_is_described_by_the_field_that_triggered_it()
    {
        Assert.Equal("CIS006", PodExclusions.DescribeExclusion("CIS006", "Regular customer"));
        Assert.Equal("Chipo N - Staff Loan", PodExclusions.DescribeExclusion("C001", " Chipo N - Staff Loan "));
    }

    /// <summary>
    /// Each shop's till sales consolidate at end of day into one SAP invoice per selling account, and
    /// from 2026-12-21 that is two accounts a shop: its US dollar one and its ZiG one. Neither invoice is
    /// delivered, so neither may be chased for a POD. COR012 is Graniteside's retired ZiG account.
    /// </summary>
    [Theory]
    [InlineData("CIS006")]
    [InlineData("COR011")]
    [InlineData("COR013")]
    [InlineData("COR007")]
    [InlineData("COR014")]
    [InlineData("COR012")]
    [InlineData("MAC009")]
    [InlineData("MAC013")]
    [InlineData(" cor013 ")]
    public void Both_of_each_shops_selling_accounts_are_excluded(string cardCode)
    {
        Assert.True(PodExclusions.IsExcludedCardCode(cardCode));
        Assert.True(ShopInventory.Web.Common.Pods.PodExclusions.IsExcludedCardCode(cardCode));
    }

    /// <summary>
    /// The Web compiles the API's own file rather than holding a copy, so the POD upload page cannot
    /// come to disagree with the API about which partners it refuses. This holds it to that.
    /// </summary>
    [Fact]
    public void The_web_refuses_exactly_the_partners_the_api_refuses()
    {
        Assert.True(PodExclusions.ExcludedCardCodes.SetEquals(
            ShopInventory.Web.Common.Pods.PodExclusions.ExcludedCardCodes));
        Assert.Equal(
            PodExclusions.ExcludedCardNameFragments,
            ShopInventory.Web.Common.Pods.PodExclusions.ExcludedCardNameFragments);
    }

    /// <summary>
    /// The POD workbook's own exclusions sit on top of the API's list, so a shop's consolidated invoice
    /// that reached the Web by any route (a cached snapshot, a linked credit note) still falls out of it.
    /// </summary>
    [Theory]
    [InlineData("COR011")]
    [InlineData("COR013")]
    [InlineData("COR014")]
    [InlineData("MAC013")]
    [InlineData("CIS006")]
    public void The_pod_workbook_drops_a_shops_consolidated_invoice(string cardCode)
    {
        var report = new ShopInventory.Web.Models.PodUploadStatusReport
        {
            Items = [WebItem(7001, "SPA059 USD"), WebItem(7002, cardCode)]
        };

        var scoped = ShopInventory.Web.Services.ReportExportService.ApplyPodReportingScope(report);

        Assert.Equal([7001], scoped.Items.Select(item => item.DocNum));
    }

    private static ShopInventory.Web.Models.PodUploadStatusItem WebItem(int docNum, string cardCode) => new()
    {
        DocEntry = docNum,
        DocNum = docNum,
        DocDate = "2026-12-21",
        CardCode = cardCode,
        CardName = "Till sales",
        DocTotal = 100m,
        DocCurrency = "USD",
        CreatedLocation = "Cheeseman"
    };

    /// <summary>
    /// The POD list runs on PostgreSQL, so an untranslatable predicate would only fail at request
    /// time. Rendering the SQL proves both halves of the exclusion survive translation.
    /// </summary>
    [Fact]
    public void Pod_list_exclusion_query_translates_on_postgres()
    {
        using var context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql("Host=localhost;Database=pod-exclusion-translation-check")
                .Options);

        var sql = DocumentService.GetPodExcludedInvoiceDocEntries(context).ToQueryString();

        Assert.Contains("ILIKE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UNION", sql, StringComparison.OrdinalIgnoreCase);
    }
}
