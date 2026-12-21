using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>The stock shortage message on the invoice form is text, one line per item, and is shown as text.</summary>
public sealed class CreateInvoiceErrorTextTests
{
    private static InvoiceService Service() => new(new HttpClient(), NullLogger<InvoiceService>.Instance);

    [Fact]
    public void A_stock_shortage_reads_as_plain_lines()
    {
        var message = Service().TryParseBatchValidationError("""
            {"isValid":false,"errors":[
              {"itemCode":"CHE<b>001","warehouseCode":"KEF01","requestedQuantity":10.000,"availableQuantity":4,
               "suggestedAction":"Reduce quantity to 4 or transfer more stock"},
              {"itemCode":"YOG002","requestedQuantity":3,"availableQuantity":0}]}
            """);

        Assert.Equal(
            """
            Some items don't have enough stock to complete this invoice:
            • CHE<b>001 (warehouse: KEF01): you requested 10, but only 4 is available. Try reducing the quantity to 4, or ask for a stock transfer.
            • YOG002: you requested 3, but none is available.
            Please adjust the quantities and try again.
            """.ReplaceLineEndings("\n"),
            message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"isValid\":true}")]
    [InlineData("{\"message\":\"Refused\"}")]
    public void Any_other_answer_is_left_to_the_general_message(string body) =>
        Assert.Null(Service().TryParseBatchValidationError(body));

    [Fact]
    public void The_form_shows_the_message_as_text()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "ShopInventory.sln")))
        {
            folder = folder.Parent;
        }

        var page = File.ReadAllText(Path.Combine(
            folder.FullName, "ShopInventory.Web", "Components", "Pages", "CreateInvoice.razor"));

        Assert.Contains("white-space: pre-line\">@errorMessage<", page);
        Assert.DoesNotContain("MarkupString", page);
    }
}
