using System.Reflection;
using System.Text.Json;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>The two ways <c>VanInvoiceReader</c> gets an invoice's lines, answered from a set of invoices.</summary>
internal static class VanInvoiceLineStub
{
    /// <summary>The invoice as SAP's list returns it when lines are not asked for.</summary>
    public static Invoice HeaderOf(Invoice invoice)
    {
        var header = JsonSerializer.Deserialize<Invoice>(JsonSerializer.Serialize(invoice))!;
        header.DocumentLines = null;
        return header;
    }

    /// <summary>The answer to <paramref name="method"/>, or null when it is not one of the two.</summary>
    public static object? Answer(MethodInfo method, object?[]? args, IEnumerable<Invoice> invoices) =>
        method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetVanInvoiceLinesAsync) => Task.FromResult(invoices
                .Where(invoice => invoice.CardCode == (string)args![0]!
                                  && invoice.DocEntry >= (int)args[1]!
                                  && invoice.DocEntry <= (int)args[2]!
                                  && invoice.DocumentLines is { Count: > 0 })
                .ToDictionary(invoice => invoice.DocEntry, invoice => invoice.DocumentLines!)),
            nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDocEntriesAsync) => Task.FromResult(invoices
                .Where(invoice => ((IEnumerable<int>)args![0]!).Contains(invoice.DocEntry))
                .ToList()),
            _ => null
        };
}
