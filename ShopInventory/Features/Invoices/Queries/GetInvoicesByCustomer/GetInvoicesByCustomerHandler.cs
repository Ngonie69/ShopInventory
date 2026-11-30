using System.Globalization;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Common.Mobile;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Mappings;
using ShopInventory.Models;
using ShopInventory.Services;
using Microsoft.Extensions.Options;

namespace ShopInventory.Features.Invoices.Queries.GetInvoicesByCustomer;

public sealed class GetInvoicesByCustomerHandler(
    ApplicationDbContext db,
    ISAPServiceLayerClient sapClient,
    IAuditService auditService,
    IMemoryCache cache,
    IOptions<SAPSettings> settings,
    ILogger<GetInvoicesByCustomerHandler> logger
) : IRequestHandler<GetInvoicesByCustomerQuery, ErrorOr<InvoiceDateResponseDto>>
{
    /// <summary>
    /// How long a customer's invoice count, read for page 1, is reused for the pages after it.
    /// </summary>
    /// <remarks>
    /// A handset loads a customer's whole history 25 invoices at a time. On 2026-11-30 one walk of
    /// SIM001 FCA took 122 pages in 85 seconds, and every page asked SAP twice, once for the page and
    /// once for a fresh <c>$count</c>: about 980 SAP reads across four customers in the busiest hours.
    /// The count only fills <c>TotalCount</c> and <c>TotalPages</c> now. <c>HasMore</c> comes from
    /// reading one row past the page, and the last page states its own total, so a count a few minutes
    /// old cannot end a walk early. Page 1 always reads a fresh count.
    /// </remarks>
    internal static readonly TimeSpan PagedCountLifetime = TimeSpan.FromMinutes(5);

    public async Task<ErrorOr<InvoiceDateResponseDto>> Handle(
        GetInvoicesByCustomerQuery request,
        CancellationToken cancellationToken)
    {
        if (!settings.Value.Enabled)
            return Errors.Invoice.SapDisabled;

        if (string.IsNullOrWhiteSpace(request.CardCode))
            return Errors.Invoice.CustomerCodeRequired;

        if (request.RestrictToAssignedCustomers)
        {
            if (!request.RequestingUserId.HasValue)
                return Errors.Auth.Unauthenticated;

            var user = await db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == request.RequestingUserId.Value, cancellationToken);

            if (user is null)
                return Errors.Auth.UserNotFound;

            var customerCodes = await MobileAssignedCustomerScope.GetEffectiveCustomerCodesAsync(
                db,
                user,
                logger,
                cancellationToken);

            var hasAssignedCustomer = customerCodes
            .Any(code => string.Equals(code, request.CardCode, StringComparison.OrdinalIgnoreCase));

            if (!hasAssignedCustomer)
            {
                try
                {
                    await auditService.LogAsync(
                        AuditActions.ViewInvoices,
                        "Customer",
                        request.CardCode,
                        $"Blocked invoice lookup for unassigned customer {request.CardCode}.",
                        false,
                            "Customer is not assigned to the current mobile user.");
                }
                catch
                {
                }

                return BuildEmptyResponse(request);
            }
        }

        try
        {
            var filterFromDate = request.FromDate.HasValue && request.ToDate.HasValue ? request.FromDate : null;
            var filterToDate = request.FromDate.HasValue && request.ToDate.HasValue ? request.ToDate : null;
            var usePagination = request.Page.HasValue || request.PageSize.HasValue;

            List<Invoice> invoices;
            int currentPage;
            int currentPageSize;
            int totalCount;
            int totalPages;
            bool hasMore;

            if (usePagination)
            {
                currentPage = Math.Max(request.Page ?? 1, 1);
                currentPageSize = Math.Clamp(request.PageSize ?? 20, 1, 100);
                var skip = (currentPage - 1) * currentPageSize;

                // One row more than the page, so whether another page follows is SAP's own answer rather
                // than a count's. See PagedCountLifetime for why the count is not read on every page.
                var read = await sapClient.GetPagedInvoicesByOffsetAsync(skip, currentPageSize + 1, null, request.CardCode, filterFromDate, filterToDate, cancellationToken: cancellationToken);
                hasMore = read.Count > currentPageSize;
                invoices = hasMore ? read.Take(currentPageSize).ToList() : read;

                // What this page proves exists. An empty page proves nothing: it may be past the end.
                var lowerBound = invoices.Count == 0 ? 0 : skip + invoices.Count + (hasMore ? 1 : 0);
                totalCount = !hasMore && (invoices.Count > 0 || skip == 0)
                    ? lowerBound
                    : Math.Max(
                        await CountAsync(request.CardCode, filterFromDate, filterToDate, currentPage, lowerBound, cancellationToken),
                        lowerBound);
                totalPages = (int)Math.Ceiling(totalCount / (double)currentPageSize);
            }
            else if (filterFromDate.HasValue && filterToDate.HasValue)
            {
                invoices = await sapClient.GetInvoicesByCustomerAsync(
                    request.CardCode,
                    filterFromDate.Value,
                    filterToDate.Value,
                    request.IncludeLines,
                    cancellationToken);
                currentPage = 1;
                currentPageSize = invoices.Count;
                totalCount = invoices.Count;
                totalPages = invoices.Count > 0 ? 1 : 0;
                hasMore = false;
            }
            else
            {
                invoices = await sapClient.GetInvoicesByCustomerAsync(request.CardCode, cancellationToken);
                currentPage = 1;
                currentPageSize = invoices.Count;
                totalCount = invoices.Count;
                totalPages = invoices.Count > 0 ? 1 : 0;
                hasMore = false;
            }

            if (usePagination)
            {
                logger.LogInformation(
                    "Retrieved {Count} invoices for customer {CardCode} (page {Page} of {TotalPages})",
                    invoices.Count, request.CardCode, currentPage, totalPages);
            }
            else
            {
                logger.LogInformation("Retrieved {Count} invoices for customer {CardCode}", invoices.Count, request.CardCode);
            }

            var response = new InvoiceDateResponseDto
            {
                Customer = request.CardCode,
                FromDate = filterFromDate?.ToString("yyyy-MM-dd"),
                ToDate = filterToDate?.ToString("yyyy-MM-dd"),
                Page = currentPage,
                PageSize = currentPageSize,
                Count = invoices.Count,
                TotalCount = totalCount,
                TotalPages = totalPages,
                HasMore = hasMore,
                Invoices = invoices.ToDto()
            };

            await FiscalDocumentStatusProjector.EnrichInvoicesAsync(db, response.Invoices, cancellationToken);

            try
            {
                await auditService.LogAsync(
                    AuditActions.ViewInvoices,
                    "Customer",
                    request.CardCode,
                    $"Loaded {response.Count} invoice(s) for customer {request.CardCode}.",
                    true);
            }
            catch
            {
            }

            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(
                "Invoice lookup for customer {CardCode} was canceled by the caller",
                request.CardCode);
            throw;
        }
        catch (TaskCanceledException ex)
        {
            logger.LogWarning(ex, "SAP invoice lookup timed out for customer {CardCode}", request.CardCode);
            return Errors.Invoice.SapTimeout;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Network error connecting to SAP Service Layer");
            return Errors.Invoice.SapConnectionError(ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error retrieving invoices for customer {CardCode}", request.CardCode);
            return Errors.Invoice.CreationFailed(ex.Message);
        }
    }

    /// <summary>
    /// The customer's invoice count for the range: fresh for page 1, and from the last fresh read for a
    /// later page while it is <see cref="PagedCountLifetime"/> old or less.
    /// </summary>
    /// <remarks>
    /// A count below <c>lowerBound</c>, what the page already proves exists, is not kept: SAP's
    /// <c>$count</c> answers 0 when it fails.
    /// </remarks>
    private async Task<int> CountAsync(
        string cardCode,
        DateTime? fromDate,
        DateTime? toDate,
        int page,
        int lowerBound,
        CancellationToken cancellationToken)
    {
        var key = PagedCountKey(cardCode, fromDate, toDate);

        if (page > 1 && cache.TryGetValue(key, out int cached))
        {
            return cached;
        }

        var count = await sapClient.GetInvoicesCountAsync(null, cardCode, fromDate, toDate, cancellationToken: cancellationToken);

        if (count >= lowerBound)
        {
            cache.Set(key, count, PagedCountLifetime);
        }

        return count;
    }

    internal static string PagedCountKey(string cardCode, DateTime? fromDate, DateTime? toDate)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"customer-invoice-count:{cardCode.Trim().ToUpperInvariant()}:{fromDate:yyyy-MM-dd}:{toDate:yyyy-MM-dd}");

    private static InvoiceDateResponseDto BuildEmptyResponse(GetInvoicesByCustomerQuery request)
    {
        var filterFromDate = request.FromDate.HasValue && request.ToDate.HasValue ? request.FromDate : null;
        var filterToDate = request.FromDate.HasValue && request.ToDate.HasValue ? request.ToDate : null;

        return new InvoiceDateResponseDto
        {
            Customer = request.CardCode,
            FromDate = filterFromDate?.ToString("yyyy-MM-dd"),
            ToDate = filterToDate?.ToString("yyyy-MM-dd"),
            Page = Math.Max(request.Page ?? 1, 1),
            PageSize = request.PageSize.HasValue ? Math.Clamp(request.PageSize.Value, 1, 100) : 20,
            Count = 0,
            TotalCount = 0,
            TotalPages = 0,
            HasMore = false,
            Invoices = new List<InvoiceDto>()
        };
    }
}
