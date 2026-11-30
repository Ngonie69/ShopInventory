using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common;
using ShopInventory.Common.Pods;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Services;
using System.Globalization;

namespace ShopInventory.Features.Invoices.Queries.ValidateBulkPods;

public sealed class ValidateBulkPodsHandler(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    IDocumentService documentService,
    IOptions<SAPSettings> settings,
    ILogger<ValidateBulkPodsHandler> logger
) : IRequestHandler<ValidateBulkPodsQuery, ErrorOr<BulkPodValidationResponseDto>>
{
    /// <summary>
    /// Fixed SqlCode: every value this statement varies on is bound, so one object serves every
    /// range. The previous content-addressed form left one undeletable OUQR row per bucket ever
    /// validated — 115 of them on production as of 2026-08-20, across two prefix spellings.
    /// </summary>
    internal const string SalesOrderLinkQueryCode = "POD_SO_RANGE";

    /// <summary>
    /// Invoices raised against a range of sales orders. Constant text; the range binds.
    /// </summary>
    internal const string SalesOrderLinkSql = @"
SELECT DISTINCT
    so.""DocEntry"" AS ""SalesOrderDocEntry"",
    so.""DocNum"" AS ""SalesOrderDocNum"",
    so.""CardCode"" AS ""CustomerCode"",
    so.""CardName"" AS ""CustomerName"",
    inv.""DocEntry"" AS ""InvoiceDocEntry"",
    inv.""DocNum"" AS ""InvoiceDocNum"",
    inv.""DocDate"" AS ""InvoiceDocDate""
FROM ORDR so
INNER JOIN INV1 invl
        ON invl.""BaseType"" = 17
       AND invl.""BaseEntry"" = so.""DocEntry""
INNER JOIN OINV inv
        ON inv.""DocEntry"" = invl.""DocEntry""
WHERE so.""DocNum"" >= :docNumStart AND so.""DocNum"" <= :docNumEnd
ORDER BY so.""DocNum"", inv.""DocDate"", inv.""DocNum""";

    public async Task<ErrorOr<BulkPodValidationResponseDto>> Handle(
        ValidateBulkPodsQuery request,
        CancellationToken cancellationToken)
    {
        if (!settings.Value.Enabled)
            return Errors.Invoice.SapDisabled;

        var invoiceResults = await ValidateInvoiceDocNumsAsync(request.DocNums, cancellationToken);
        var salesOrderResults = await ValidateSalesOrderDocNumsAsync(request.SalesOrderDocNums, cancellationToken);

        return new BulkPodValidationResponseDto
        {
            Results = invoiceResults.Concat(salesOrderResults).ToList()
        };
    }

    private async Task<List<BulkPodValidationResultDto>> ValidateInvoiceDocNumsAsync(
        IReadOnlyList<int> requestedDocNumsInput,
        CancellationToken cancellationToken)
    {
        var requestedDocNums = requestedDocNumsInput
            .Where(docNum => docNum > 0)
            .Distinct()
            .ToList();

        if (requestedDocNums.Count == 0)
            return [];

        var cachedRows = await context.Invoices
            .AsNoTracking()
            .Where(invoice =>
                invoice.SAPDocNum.HasValue &&
                invoice.SAPDocEntry.HasValue &&
                requestedDocNums.Contains(invoice.SAPDocNum.Value))
            .Select(invoice => new BulkPodValidationResultDto
            {
                DocNum = invoice.SAPDocNum!.Value,
                DocEntry = invoice.SAPDocEntry,
                ResolvedInvoiceDocNum = invoice.SAPDocNum,
                ResolvedInvoiceDocEntry = invoice.SAPDocEntry,
                LinkedInvoiceCount = 1,
                CardCode = invoice.CardCode,
                CardName = invoice.CardName,
                Found = true
            })
            .ToListAsync(cancellationToken);

        var resultsByDocNum = cachedRows
            .GroupBy(invoice => invoice.DocNum)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(invoice => invoice.DocEntry.HasValue)
                    .ThenByDescending(invoice => !string.IsNullOrWhiteSpace(invoice.CardCode))
                    .ThenByDescending(invoice => !string.IsNullOrWhiteSpace(invoice.CardName))
                    .First());

        var missingDocNums = requestedDocNums
            .Where(docNum => !resultsByDocNum.ContainsKey(docNum))
            .ToList();

        var lookupFailures = new Dictionary<int, string>();

        if (missingDocNums.Count > 0)
        {
            try
            {
                var sapInvoices = await sapClient.GetInvoicesByDocNumsAsync(missingDocNums, cancellationToken);
                foreach (var invoice in sapInvoices
                    .Where(invoice => invoice.DocNum > 0)
                    .GroupBy(invoice => invoice.DocNum)
                    .Select(group => group.First()))
                {
                    resultsByDocNum[invoice.DocNum] = new BulkPodValidationResultDto
                    {
                        DocNum = invoice.DocNum,
                        DocEntry = invoice.DocEntry,
                        ResolvedInvoiceDocNum = invoice.DocNum,
                        ResolvedInvoiceDocEntry = invoice.DocEntry,
                        LinkedInvoiceCount = 1,
                        CardCode = invoice.CardCode,
                        CardName = invoice.CardName,
                        Found = true
                    };
                }
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Timed out while bulk-validating {Count} POD invoice numbers", missingDocNums.Count);
                foreach (var docNum in missingDocNums)
                    lookupFailures[docNum] = $"Invoice #{docNum} lookup failed (SAP timeout)";
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Network error while bulk-validating {Count} POD invoice numbers", missingDocNums.Count);
                foreach (var docNum in missingDocNums)
                    lookupFailures[docNum] = $"Invoice #{docNum} lookup failed (SAP connection error)";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller left. Nobody reads the answer, so ask SAP nothing more for it.
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unexpected error while bulk-validating {Count} POD invoice numbers", missingDocNums.Count);
                foreach (var docNum in missingDocNums)
                    lookupFailures[docNum] = $"Invoice #{docNum} lookup failed";
            }
        }

        var docEntries = resultsByDocNum.Values
            .Where(result => result.Found && result.DocEntry.HasValue)
            .Select(result => result.DocEntry!.Value)
            .Distinct()
            .ToList();

        var podStatusByDocEntry = await documentService.GetPodStatusByDocEntriesAsync(docEntries, cancellationToken);

        foreach (var result in resultsByDocNum.Values)
        {
            if (result.Found && PodExclusions.IsExcluded(result.CardCode, result.CardName))
            {
                result.Found = false;
                result.ErrorMessage = $"Excluded BP ({PodExclusions.DescribeExclusion(result.CardCode, result.CardName)})";
                continue;
            }

            if (result.DocEntry.HasValue && podStatusByDocEntry.TryGetValue(result.DocEntry.Value, out var podStatus))
                result.ExistingPodCount = podStatus.Count;
        }

        var results = requestedDocNums.Select(docNum =>
        {
            if (resultsByDocNum.TryGetValue(docNum, out var result))
                return result;

            return new BulkPodValidationResultDto
            {
                DocNum = docNum,
                Found = false,
                LookupFailed = lookupFailures.ContainsKey(docNum),
                ErrorMessage = lookupFailures.TryGetValue(docNum, out var errorMessage)
                    ? errorMessage
                    : $"Invoice #{docNum} not found in SAP"
            };
        }).ToList();

        return results;
    }

    private async Task<List<BulkPodValidationResultDto>> ValidateSalesOrderDocNumsAsync(
        IReadOnlyList<int> requestedSalesOrderDocNumsInput,
        CancellationToken cancellationToken)
    {
        var requestedSalesOrderDocNums = requestedSalesOrderDocNumsInput
            .Where(docNum => docNum > 0)
            .Distinct()
            .ToList();

        if (requestedSalesOrderDocNums.Count == 0)
            return [];

        var linkedInvoices = new List<(int SalesOrderDocEntry, int SalesOrderDocNum, string? CustomerCode, string? CustomerName, int InvoiceDocEntry, int InvoiceDocNum, DateTime? InvoiceDocDate)>();
        var lookupFailures = new Dictionary<int, string>();
        var locallyResolvedSalesOrderDocNums = new HashSet<int>();

        var localLinks = await context.SalesOrders
            .AsNoTracking()
            .Where(order =>
                order.SAPDocNum.HasValue &&
                requestedSalesOrderDocNums.Contains(order.SAPDocNum.Value) &&
                order.Invoice != null &&
                order.Invoice.SAPDocEntry.HasValue &&
                order.Invoice.SAPDocNum.HasValue)
            .Select(order => new
            {
                SalesOrderDocEntry = order.SAPDocEntry ?? order.Id,
                SalesOrderDocNum = order.SAPDocNum!.Value,
                CustomerCode = order.CardCode,
                CustomerName = order.CardName,
                InvoiceDocEntry = order.Invoice!.SAPDocEntry!.Value,
                InvoiceDocNum = order.Invoice.SAPDocNum!.Value,
                InvoiceDocDate = (DateTime?)order.Invoice.DocDate
            })
            .ToListAsync(cancellationToken);

        foreach (var link in localLinks)
        {
            linkedInvoices.Add((
                link.SalesOrderDocEntry,
                link.SalesOrderDocNum,
                link.CustomerCode,
                link.CustomerName,
                link.InvoiceDocEntry,
                link.InvoiceDocNum,
                link.InvoiceDocDate));
            locallyResolvedSalesOrderDocNums.Add(link.SalesOrderDocNum);
        }

        var unresolvedSalesOrderDocNums = requestedSalesOrderDocNums
            .Where(docNum => !locallyResolvedSalesOrderDocNums.Contains(docNum))
            .ToList();

        // Ranges rather than the exact doc nums: see SqlIdRangeCover. The range now binds, so the
        // statement is constant and SAP holds one object for this path; the cover survives to keep
        // each execution a bounded seek rather than a scan of the whole span. Surplus rows are
        // filtered below.
        var unresolvedSalesOrderDocNumSet = unresolvedSalesOrderDocNums.ToHashSet();

        // Every range runs the same statement against the same SAP, so once one fails the rest would
        // only fail the same way, each after its own retries. They are reported failed without asking.
        var sapLookupFailed = false;

        foreach (var (rangeStart, rangeEnd) in SqlIdRangeCover.Cover(unresolvedSalesOrderDocNums))
        {
            // Failure reporting is per requested doc num, so narrow the range back down first.
            var rangeDocNums = unresolvedSalesOrderDocNums
                .Where(docNum => docNum >= rangeStart && docNum <= rangeEnd)
                .ToList();

            if (sapLookupFailed)
            {
                foreach (var docNum in rangeDocNums)
                    lookupFailures[docNum] = $"Sales order #{docNum} invoice lookup skipped (SAP unavailable)";
                continue;
            }

            try
            {
                // One object shared by every caller, each binding its own range on its own request.
                // Concurrent callers cannot read each other's rows: the values travel with the
                // execution, not with the stored statement.
                var rows = await sapClient.ExecuteParameterisedSqlQueryAsync(
                    SalesOrderLinkQueryCode,
                    "Sales order POD links",
                    SalesOrderLinkSql,
                    new Dictionary<string, string>
                    {
                        ["docNumStart"] = rangeStart.ToString(CultureInfo.InvariantCulture),
                        ["docNumEnd"] = rangeEnd.ToString(CultureInfo.InvariantCulture)
                    },
                    cancellationToken);

                foreach (var row in rows)
                {
                    var salesOrderDocEntry = TryGetInt32(row, "SalesOrderDocEntry");
                    var salesOrderDocNum = TryGetInt32(row, "SalesOrderDocNum");
                    var invoiceDocEntry = TryGetInt32(row, "InvoiceDocEntry");
                    var invoiceDocNum = TryGetInt32(row, "InvoiceDocNum");

                    if (!salesOrderDocEntry.HasValue || !salesOrderDocNum.HasValue || !invoiceDocEntry.HasValue || !invoiceDocNum.HasValue)
                        continue;

                    // The range spans doc nums nobody asked about; keep only the requested ones.
                    if (!unresolvedSalesOrderDocNumSet.Contains(salesOrderDocNum.Value))
                        continue;

                    linkedInvoices.Add((
                        salesOrderDocEntry.Value,
                        salesOrderDocNum.Value,
                        TryGetString(row, "CustomerCode"),
                        TryGetString(row, "CustomerName"),
                        invoiceDocEntry.Value,
                        invoiceDocNum.Value,
                        TryGetDateTime(row, "InvoiceDocDate")));
                }
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Timed out while resolving invoice links for {Count} sales orders", rangeDocNums.Count);
                foreach (var docNum in rangeDocNums)
                    lookupFailures[docNum] = $"Sales order #{docNum} invoice lookup failed (SAP timeout)";
                sapLookupFailed = true;
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Network error while resolving invoice links for {Count} sales orders", rangeDocNums.Count);
                foreach (var docNum in rangeDocNums)
                    lookupFailures[docNum] = $"Sales order #{docNum} invoice lookup failed (SAP connection error)";
                sapLookupFailed = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller left. Logged as "Unexpected error" before, eight times on 2026-11-30.
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unexpected error while resolving invoice links for {Count} sales orders", rangeDocNums.Count);
                foreach (var docNum in rangeDocNums)
                    lookupFailures[docNum] = $"Sales order #{docNum} invoice lookup failed";
                sapLookupFailed = true;
            }
        }

        var linksBySalesOrderDocNum = linkedInvoices
            .GroupBy(link => link.SalesOrderDocNum)
            .ToDictionary(group => group.Key, group => group.ToList());

        var linkedInvoiceDocEntries = linkedInvoices
            .Select(link => link.InvoiceDocEntry)
            .Distinct()
            .ToList();

        var podStatusByDocEntry = await documentService.GetPodStatusByDocEntriesAsync(linkedInvoiceDocEntries, cancellationToken);

        return requestedSalesOrderDocNums.Select(salesOrderDocNum =>
        {
            if (!linksBySalesOrderDocNum.TryGetValue(salesOrderDocNum, out var links) || links.Count == 0)
            {
                return new BulkPodValidationResultDto
                {
                    SalesOrderDocNum = salesOrderDocNum,
                    Found = false,
                    LookupFailed = lookupFailures.ContainsKey(salesOrderDocNum),
                    ErrorMessage = lookupFailures.TryGetValue(salesOrderDocNum, out var errorMessage)
                        ? errorMessage
                        : $"No invoices found for sales order #{salesOrderDocNum}"
                };
            }

            var firstLink = links[0];
            if (PodExclusions.IsExcluded(firstLink.CustomerCode, firstLink.CustomerName))
            {
                // No POD is wanted, but the order was still invoiced, and Mobile Orders links to that
                // invoice. Every van account is excluded, so leaving it out hid the invoice on every
                // van sales order. DocNum stays empty: Found is false, so nothing is filed against it.
                var latestInvoice = links
                    .OrderByDescending(link => link.InvoiceDocDate ?? DateTime.MinValue)
                    .ThenByDescending(link => link.InvoiceDocNum)
                    .First();

                return new BulkPodValidationResultDto
                {
                    SalesOrderDocNum = salesOrderDocNum,
                    SalesOrderDocEntry = firstLink.SalesOrderDocEntry,
                    ResolvedInvoiceDocNum = latestInvoice.InvoiceDocNum,
                    ResolvedInvoiceDocEntry = latestInvoice.InvoiceDocEntry,
                    CardCode = firstLink.CustomerCode,
                    CardName = firstLink.CustomerName,
                    LinkedInvoiceCount = links.Count,
                    Found = false,
                    ErrorMessage = $"Excluded BP ({PodExclusions.DescribeExclusion(firstLink.CustomerCode, firstLink.CustomerName)})"
                };
            }

            var resolvedInvoice = links
                .Select(link => new
                {
                    Link = link,
                    PodStatus = podStatusByDocEntry.TryGetValue(link.InvoiceDocEntry, out var podStatus)
                        ? podStatus
                        : null
                })
                .OrderByDescending(item => item.PodStatus?.Count > 0)
                .ThenByDescending(item => item.PodStatus?.UploadedAt ?? DateTime.MinValue)
                .ThenByDescending(item => item.Link.InvoiceDocDate ?? DateTime.MinValue)
                .ThenByDescending(item => item.Link.InvoiceDocNum)
                .First()
                .Link;

            var totalPodCount = links.Sum(link =>
                podStatusByDocEntry.TryGetValue(link.InvoiceDocEntry, out var podStatus)
                    ? podStatus.Count
                    : 0);

            return new BulkPodValidationResultDto
            {
                DocNum = resolvedInvoice.InvoiceDocNum,
                DocEntry = resolvedInvoice.InvoiceDocEntry,
                SalesOrderDocNum = salesOrderDocNum,
                SalesOrderDocEntry = resolvedInvoice.SalesOrderDocEntry,
                ResolvedInvoiceDocNum = resolvedInvoice.InvoiceDocNum,
                ResolvedInvoiceDocEntry = resolvedInvoice.InvoiceDocEntry,
                LinkedInvoiceCount = links.Count,
                CardCode = firstLink.CustomerCode,
                CardName = firstLink.CustomerName,
                Found = true,
                ExistingPodCount = totalPodCount
            };
        }).ToList();
    }

    private static int? TryGetInt32(IReadOnlyDictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var value) || value is null)
            return null;

        return value switch
        {
            int intValue => intValue,
            long longValue when longValue >= int.MinValue && longValue <= int.MaxValue => (int)longValue,
            decimal decimalValue when decimalValue >= int.MinValue && decimalValue <= int.MaxValue => (int)decimalValue,
            string stringValue when int.TryParse(stringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static string? TryGetString(IReadOnlyDictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var value) || value is null)
            return null;

        return value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static DateTime? TryGetDateTime(IReadOnlyDictionary<string, object?> row, string key)
    {
        var value = TryGetString(row, key);
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed
            : null;
    }
}
