using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Mappings;

namespace ShopInventory.Services;

/// <summary>
/// Service implementation for Credit Note operations - Fetches from SAP Business One
/// </summary>
public class CreditNoteService : ICreditNoteService
{
    private const decimal CreditAmountTolerance = 0.01m;

    /// <summary>Decimal noise allowed between a requested quantity and what SAP holds open on the line.</summary>
    private const decimal QuantityTolerance = 0.0001m;

    private readonly ApplicationDbContext _context;
    private readonly ISAPServiceLayerClient _sapClient;
    private readonly IFiscalizationService _fiscalizationService;
    private readonly ICreditNoteProjectionSyncService _projectionSyncService;
    private readonly IStockLedger _stockLedger;
    private readonly FiscalisationSettings _fiscalisationSettings;
    private readonly ILogger<CreditNoteService> _logger;

    public CreditNoteService(
        ApplicationDbContext context,
        ISAPServiceLayerClient sapClient,
        IFiscalizationService fiscalizationService,
        ICreditNoteProjectionSyncService projectionSyncService,
        IStockLedger stockLedger,
        IOptions<FiscalisationSettings> fiscalisationSettings,
        ILogger<CreditNoteService> logger)
    {
        _context = context;
        _sapClient = sapClient;
        _fiscalizationService = fiscalizationService;
        _projectionSyncService = projectionSyncService;
        _stockLedger = stockLedger;
        _fiscalisationSettings = fiscalisationSettings.Value;
        _logger = logger;
    }

    /// <summary>
    /// Puts the returned units back on the shared stock ledger.
    /// </summary>
    /// <remarks>
    /// The ledger is the snapshot at 07:00 less everything the system has promised since, and a
    /// return is the one thing that moves it the other way. Without this it only ever falls: by
    /// evening a shop that took a morning delivery back would be refused sales for stock standing in
    /// front of the cashier, until the next morning's fetch restated the position.
    ///
    /// <para>
    /// Only when the goods actually come back. <c>RestockItems</c> is what says so — a price
    /// adjustment or a post-sale discount credits money and moves nothing on a shelf, and returning
    /// units for one would invent stock that does not exist.
    /// </para>
    ///
    /// <para>
    /// After the SAP post, never before. A credit note that SAP refuses returns nothing, and the
    /// ledger reading low is the safe direction to be wrong in.
    /// </para>
    /// </remarks>
    private async Task ReturnRestockedUnitsToLedgerAsync(
        CreateCreditNoteRequest request,
        int docNum,
        CancellationToken cancellationToken)
    {
        if (!request.RestockItems || request.Lines is null)
        {
            return;
        }

        var returned = request.Lines
            .Select(line => new StockLedgerLine(
                line.ItemCode ?? string.Empty,
                line.WarehouseCode ?? request.RestockWarehouseCode ?? string.Empty,
                line.Quantity))
            .Where(line => !string.IsNullOrWhiteSpace(line.ItemCode)
                        && !string.IsNullOrWhiteSpace(line.WarehouseCode)
                        && line.Quantity > 0)
            .ToList();

        if (returned.Count == 0)
        {
            return;
        }

        try
        {
            await _stockLedger.ReleaseAsync(
                returned,
                $"credit note {docNum}",
                $"credit-note:{docNum}",
                cancellationToken);
        }
        catch (Exception ex)
        {
            // The credit note is in SAP and that is what matters. A ledger that did not take the
            // units back is short until the morning fetch, which refuses sales rather than
            // allowing them.
            _logger.LogWarning(ex,
                "Credit note {DocNum} posted, but its units could not be returned to the stock ledger",
                docNum);
        }
    }

    public async Task<CreditNoteDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        // Try to get from SAP first (by DocEntry)
        try
        {
            var sapCreditNote = await _sapClient.GetCreditNoteByDocEntryAsync(id, cancellationToken);
            if (sapCreditNote != null)
                return MapFromSAP(sapCreditNote);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch credit note {Id} from SAP, falling back to local DB", id);
        }

        // Fallback to local database
        var creditNote = await _context.CreditNotes
            .Include(c => c.Lines)
            .Include(c => c.CreatedByUser)
            .Include(c => c.ApprovedByUser)
            .Include(c => c.OriginalInvoice)
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id || c.SAPDocEntry == id, cancellationToken);

        return creditNote == null ? null : MapToDto(creditNote);
    }

    public async Task<CreditNoteDto?> GetByCreditNoteNumberAsync(string creditNoteNumber, CancellationToken cancellationToken = default)
    {
        var creditNote = await _context.CreditNotes
            .Include(c => c.Lines)
            .Include(c => c.CreatedByUser)
            .Include(c => c.ApprovedByUser)
            .Include(c => c.OriginalInvoice)
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.CreditNoteNumber == creditNoteNumber, cancellationToken);

        return creditNote == null ? null : MapToDto(creditNote);
    }

    public async Task<List<CreditNoteDto>> GetByInvoiceIdAsync(int invoiceId, CancellationToken cancellationToken = default)
    {
        // Try to get from SAP first
        try
        {
            var sapCreditNotes = await _sapClient.GetCreditNotesByInvoiceAsync(invoiceId, cancellationToken);
            if (sapCreditNotes.Any())
                return sapCreditNotes.Select(MapFromSAP).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch credit notes for invoice {InvoiceId} from SAP", invoiceId);
        }

        // Fallback to local database
        var creditNotes = await _context.CreditNotes
            .Include(c => c.Lines)
            .Include(c => c.CreatedByUser)
            .Include(c => c.ApprovedByUser)
            .Where(c => c.OriginalInvoiceId == invoiceId || c.OriginalInvoiceDocEntry == invoiceId)
            .AsNoTracking()
            .OrderByDescending(c => c.CreditNoteDate)
            .ToListAsync(cancellationToken);

        return creditNotes.Select(MapToDto).ToList();
    }

    public async Task<CreditNoteListResponseDto> GetAllAsync(int page, int pageSize, CreditNoteStatus? status = null,
        string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool includeLines = false,
        bool? vanSalesOnly = null, CancellationToken cancellationToken = default)
    {
        // The local projection answers this list in one Postgres query. SAP is the fallback, for
        // when the projection is switched off, still backfilling, or stale — and for a caller that
        // needs the lines, because the line snapshot carries no quantity to aggregate.
        if (!includeLines && await IsProjectionReadableAsync(cancellationToken))
        {
            try
            {
                return await GetAllFromProjectionAsync(page, pageSize, status, cardCode, fromDate, toDate, vanSalesOnly, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read the credit-note projection, falling back to SAP");
            }
        }

        try
        {
            // Fetch from SAP
            _logger.LogInformation("Fetching credit notes from SAP - Page: {Page}, PageSize: {PageSize}", page, pageSize);

            List<SAPCreditNote> sapCreditNotes;
            int totalCount;

            if (!string.IsNullOrEmpty(cardCode) && fromDate.HasValue && toDate.HasValue)
            {
                sapCreditNotes = await _sapClient.GetCreditNotesByCustomerAsync(cardCode, fromDate.Value, toDate.Value, cancellationToken);
                totalCount = sapCreditNotes.Count;
            }
            else if (!string.IsNullOrEmpty(cardCode))
            {
                sapCreditNotes = await _sapClient.GetCreditNotesByCustomerAsync(cardCode, cancellationToken);
                totalCount = sapCreditNotes.Count;
            }
            else if (fromDate.HasValue && toDate.HasValue)
            {
                sapCreditNotes = await _sapClient.GetCreditNotesByDateRangeAsync(fromDate.Value, toDate.Value, cancellationToken);
                totalCount = sapCreditNotes.Count;
            }
            else
            {
                // No filters at all - use date range default to avoid fetching entire SAP dataset
                var todayUtc = DateTime.UtcNow.Date;
                var defaultFrom = new DateTime(todayUtc.Year, todayUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                var defaultTo = todayUtc;
                sapCreditNotes = await _sapClient.GetCreditNotesByDateRangeAsync(defaultFrom, defaultTo, cancellationToken);
                totalCount = sapCreditNotes.Count;
            }

            // Every SAP read above carries DocumentLines, so the van question is answered from the
            // lines' base invoices against this database — before the count, so the two agree.
            if (vanSalesOnly.HasValue)
            {
                sapCreditNotes = await FilterSapCreditNotesByVanSalesAsync(sapCreditNotes, vanSalesOnly.Value, cancellationToken);
                totalCount = sapCreditNotes.Count;
            }

            return new CreditNoteListResponseDto
            {
                Page = page,
                PageSize = pageSize,
                TotalCount = totalCount,
                TotalPages = (int)Math.Ceiling(totalCount / (double)pageSize),
                CreditNotes = sapCreditNotes.Select(MapFromSAP).ToList()
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch credit notes from SAP, falling back to local DB");
            return await GetAllFromLocalAsync(page, pageSize, status, cardCode, fromDate, toDate, vanSalesOnly, cancellationToken);
        }
    }

    private async Task<List<SAPCreditNote>> FilterSapCreditNotesByVanSalesAsync(
        List<SAPCreditNote> creditNotes, bool vanSalesOnly, CancellationToken cancellationToken)
    {
        var baseInvoices = VanSaleCreditNotes.BaseInvoiceDocEntries(creditNotes);

        var vanInvoices = baseInvoices.Count == 0
            ? new HashSet<int>()
            : (await VanSaleCreditNotes.VanInvoiceDocEntries(_context)
                .Where(docEntry => baseInvoices.Contains(docEntry))
                .ToListAsync(cancellationToken))
                .ToHashSet();

        return creditNotes
            .Where(note => VanSaleCreditNotes.IsVanCreditNote(note, vanInvoices) == vanSalesOnly)
            .ToList();
    }

    private async Task<bool> IsProjectionReadableAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _projectionSyncService.IsReadyForReadsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check whether the credit-note projection is readable");
            return false;
        }
    }

    /// <summary>
    /// Serves the credit-note list from the local SAP projection.
    /// </summary>
    /// <remarks>
    /// Headers only: the projection keeps no item description, quantity or unit price, so the lines
    /// a detail view needs are read per document by <see cref="GetByIdAsync"/> rather than carried
    /// on every row of a list that never shows them. That is also why this is fast — the SAP read it
    /// replaces pulled every document's nested DocumentLines to render a table of headers.
    /// </remarks>
    private async Task<CreditNoteListResponseDto> GetAllFromProjectionAsync(int page, int pageSize, CreditNoteStatus? status,
        string? cardCode, DateTime? fromDate, DateTime? toDate, bool? vanSalesOnly, CancellationToken cancellationToken)
    {
        var (rangeFrom, rangeTo) = ResolveProjectionDateRange(cardCode, fromDate, toDate);

        // In SQL, ahead of the in-memory status filter that the count is taken after.
        var query = _context.SapCreditNoteSnapshots
            .AsNoTracking()
            .WhereVanSales(_context, vanSalesOnly);

        if (!string.IsNullOrEmpty(cardCode))
            query = query.Where(snapshot => snapshot.CardCode == cardCode);

        if (rangeFrom.HasValue)
            query = query.Where(snapshot => snapshot.DocDate >= rangeFrom.Value);

        if (rangeTo.HasValue)
            query = query.Where(snapshot => snapshot.DocDate <= rangeTo.Value);

        var snapshots = await query
            .OrderByDescending(snapshot => snapshot.DocDate)
            .ThenByDescending(snapshot => snapshot.SapDocEntry)
            .Select(snapshot => new ProjectedCreditNote(
                snapshot.SapDocEntry,
                snapshot.SapDocNum,
                snapshot.DocDate,
                snapshot.CardCode,
                snapshot.CardName,
                snapshot.DocCurrency,
                snapshot.Comments,
                snapshot.DocTotal,
                snapshot.VatSum,
                snapshot.DocumentStatus,
                snapshot.IsCancelled))
            .ToListAsync(cancellationToken);

        // Status is derived from DocumentStatus and IsCancelled rather than stored, so it is applied
        // after mapping — before paging, so the count and the page agree.
        var creditNotes = snapshots
            .Select(MapFromProjection)
            .Where(note => !status.HasValue || note.Status == status.Value)
            .ToList();

        var safePageSize = Math.Max(1, pageSize);
        var totalCount = creditNotes.Count;

        _logger.LogInformation(
            "Served {Count} credit notes from the local projection between {From:yyyy-MM-dd} and {To:yyyy-MM-dd}",
            totalCount,
            rangeFrom,
            rangeTo);

        return new CreditNoteListResponseDto
        {
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling(totalCount / (double)safePageSize),
            CreditNotes = creditNotes
                .Skip(Math.Max(0, page - 1) * safePageSize)
                .Take(safePageSize)
                .ToList()
        };
    }

    /// <summary>
    /// Mirrors the SAP path's bounds: an unfiltered request defaults to the current month rather
    /// than the whole history, and a customer lookup with no dates is left unbounded.
    /// </summary>
    private static (DateTime? From, DateTime? To) ResolveProjectionDateRange(
        string? cardCode, DateTime? fromDate, DateTime? toDate)
    {
        // DocDate is a date column written as a UTC-kind midnight, so both bounds are inclusive.
        if (fromDate.HasValue || toDate.HasValue)
        {
            return (ToProjectionDate(fromDate), ToProjectionDate(toDate));
        }

        if (!string.IsNullOrEmpty(cardCode))
        {
            return (null, null);
        }

        var todayUtc = DateTime.UtcNow.Date;
        return (
            ToProjectionDate(new DateTime(todayUtc.Year, todayUtc.Month, 1)),
            ToProjectionDate(todayUtc));
    }

    private static DateTime? ToProjectionDate(DateTime? value) =>
        value.HasValue ? DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Utc) : null;

    private static CreditNoteDto MapFromProjection(ProjectedCreditNote snapshot) => new()
    {
        Id = snapshot.SapDocEntry,
        SAPDocEntry = snapshot.SapDocEntry,
        SAPDocNum = snapshot.SapDocNum,
        CreditNoteNumber = $"SAP-CN-{snapshot.SapDocNum}",
        CreditNoteDate = snapshot.DocDate,
        CardCode = snapshot.CardCode ?? string.Empty,
        CardName = snapshot.CardName,
        Type = CreditNoteType.Return, // Default type for SAP credit notes
        Status = MapSAPStatusToLocal(snapshot.DocumentStatus, snapshot.IsCancelled ? "tYES" : null),
        Reason = snapshot.Comments,
        Comments = snapshot.Comments,
        Currency = snapshot.DocCurrency,
        ExchangeRate = 1,
        SubTotal = snapshot.DocTotal - snapshot.VatSum,
        TaxAmount = snapshot.VatSum,
        DocTotal = snapshot.DocTotal,
        AppliedAmount = 0,
        Balance = snapshot.DocTotal,
        IsSynced = true,
        Lines = new List<CreditNoteLineDto>()
    };

    /// <summary>The header columns the list needs, so EF reads no lines and no sync bookkeeping.</summary>
    private sealed record ProjectedCreditNote(
        int SapDocEntry,
        int SapDocNum,
        DateTime DocDate,
        string? CardCode,
        string? CardName,
        string? DocCurrency,
        string? Comments,
        decimal DocTotal,
        decimal VatSum,
        string? DocumentStatus,
        bool IsCancelled);

    private async Task<CreditNoteListResponseDto> GetAllFromLocalAsync(int page, int pageSize, CreditNoteStatus? status = null,
        string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool? vanSalesOnly = null,
        CancellationToken cancellationToken = default)
    {
        var fromDateUtc = NormalizeUtcDateStart(fromDate);
        var toDateExclusiveUtc = NormalizeUtcDateExclusiveEnd(toDate);

        // Applied before CountAsync, so the total and the page agree.
        var query = _context.CreditNotes
            .AsNoTracking()
            .WhereVanSales(_context, vanSalesOnly);

        if (status.HasValue)
            query = query.Where(c => c.Status == status.Value);

        if (!string.IsNullOrEmpty(cardCode))
            query = query.Where(c => c.CardCode == cardCode);

        if (fromDateUtc.HasValue)
            query = query.Where(c => c.CreditNoteDate >= fromDateUtc.Value);

        if (toDateExclusiveUtc.HasValue)
            query = query.Where(c => c.CreditNoteDate < toDateExclusiveUtc.Value);

        var totalCount = await query.CountAsync(cancellationToken);
        var creditNotes = await query
            .OrderByDescending(c => c.CreditNoteDate)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => new CreditNoteDto
            {
                Id = c.Id,
                SAPDocEntry = c.SAPDocEntry,
                SAPDocNum = c.SAPDocNum,
                CreditNoteNumber = c.CreditNoteNumber,
                CreditNoteDate = c.CreditNoteDate,
                CardCode = c.CardCode,
                CardName = c.CardName,
                Type = c.Type,
                Status = c.Status,
                OriginalInvoiceId = c.OriginalInvoiceId,
                OriginalInvoiceDocEntry = c.OriginalInvoiceDocEntry,
                Reason = c.Reason,
                Comments = c.Comments,
                Currency = c.Currency,
                ExchangeRate = c.ExchangeRate,
                SubTotal = c.SubTotal,
                TaxAmount = c.TaxAmount,
                DocTotal = c.DocTotal,
                AppliedAmount = c.AppliedAmount,
                Balance = c.Balance,
                RestockItems = c.RestockItems,
                RestockWarehouseCode = c.RestockWarehouseCode,
                CreatedByUserId = c.CreatedByUserId,
                CreatedByUserName = c.CreatedByUser != null ? c.CreatedByUser.Username : null,
                ApprovedByUserId = c.ApprovedByUserId,
                ApprovedByUserName = c.ApprovedByUser != null ? c.ApprovedByUser.Username : null,
                ApprovedDate = c.ApprovedDate,
                CreatedAt = c.CreatedAt,
                UpdatedAt = c.UpdatedAt,
                IsSynced = c.IsSynced,
                Lines = c.Lines.Select(l => new CreditNoteLineDto
                {
                    Id = l.Id,
                    LineNum = l.LineNum,
                    ItemCode = l.ItemCode,
                    ItemDescription = l.ItemDescription,
                    Quantity = l.Quantity,
                    UnitPrice = l.UnitPrice,
                    DiscountPercent = l.DiscountPercent,
                    TaxPercent = l.TaxPercent,
                    LineTotal = l.LineTotal,
                    WarehouseCode = l.WarehouseCode,
                    ReturnReason = l.ReturnReason,
                    BatchNumber = l.BatchNumber,
                    IsRestocked = l.IsRestocked
                }).ToList()
            })
            .ToListAsync(cancellationToken);

        return new CreditNoteListResponseDto
        {
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling(totalCount / (double)pageSize),
            CreditNotes = creditNotes
        };
    }

    public async Task<CreditNoteDto> CreateAsync(CreateCreditNoteRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var creditNoteNumber = await GenerateCreditNoteNumberAsync(cancellationToken);

        var creditNote = new CreditNoteEntity
        {
            CreditNoteNumber = creditNoteNumber,
            CreditNoteDate = DateTime.UtcNow,
            CardCode = request.CardCode,
            CardName = request.CardName,
            Type = request.Type,
            Status = CreditNoteStatus.Draft,
            OriginalInvoiceId = request.OriginalInvoiceId,
            OriginalInvoiceDocEntry = request.OriginalInvoiceDocEntry,
            Reason = request.Reason,
            Comments = request.Comments,
            Currency = request.Currency ?? "USD",
            RestockItems = request.RestockItems,
            RestockWarehouseCode = request.RestockWarehouseCode,
            CreatedByUserId = userId
        };

        decimal subTotal = 0;
        decimal taxAmount = 0;
        int lineNum = 0;

        foreach (var lineRequest in request.Lines)
        {
            var lineTotal = lineRequest.Quantity * lineRequest.UnitPrice * (1 - lineRequest.DiscountPercent / 100);
            var lineTax = lineTotal * lineRequest.TaxPercent / 100;

            var line = new CreditNoteLineEntity
            {
                LineNum = lineNum++,
                ItemCode = lineRequest.ItemCode,
                ItemDescription = lineRequest.ItemDescription,
                Quantity = lineRequest.Quantity,
                UnitPrice = lineRequest.UnitPrice,
                DiscountPercent = lineRequest.DiscountPercent,
                TaxPercent = lineRequest.TaxPercent,
                LineTotal = lineTotal,
                WarehouseCode = lineRequest.WarehouseCode ?? request.RestockWarehouseCode,
                ReturnReason = lineRequest.ReturnReason,
                BatchNumber = lineRequest.BatchNumber,
                OriginalInvoiceLineId = lineRequest.OriginalInvoiceLineId
            };

            creditNote.Lines.Add(line);
            subTotal += lineTotal;
            taxAmount += lineTax;
        }

        creditNote.SubTotal = subTotal;
        creditNote.TaxAmount = taxAmount;
        creditNote.DocTotal = subTotal + taxAmount;
        creditNote.Balance = creditNote.DocTotal;

        // The reference SAP will hold this credit note under, derived from the caller's idempotency
        // key. Without it a credit note reaches SAP carrying nothing anyone can search for, and a
        // post whose reply is lost cannot be found by the retry that follows it — the shape that put
        // duplicate invoices, and duplicate ZIMRA receipts, against single sales.
        request.SapReference = string.IsNullOrWhiteSpace(request.ClientRequestId)
            ? null
            : SaleReferenceNamespace.ForCreditNoteRequest(request.ClientRequestId);

        SAPCreditNote sapCreditNote;

        // Does SAP already hold this request's credit note? An earlier attempt may have committed
        // one and lost its reply. A lookup that cannot be answered throws rather than returning
        // null, and that is deliberate: "I could not ask" read as "it is not there" credits a return
        // twice.
        var alreadyPosted = request.SapReference is null
            ? null
            : await _sapClient.GetCreditNoteByReferenceAsync(request.SapReference, cancellationToken);

        if (alreadyPosted is not null)
        {
            _logger.LogWarning(
                "SAP already holds credit note DocEntry {DocEntry} under reference {Reference}; adopting it rather than posting again.",
                alreadyPosted.DocEntry, request.SapReference);

            var recorded = await FindLocalCreditNoteAsync(alreadyPosted.DocEntry, cancellationToken);
            if (recorded is not null)
            {
                // An earlier attempt got all the way through. Nothing left to do but hand it back.
                return MapToDto(recorded);
            }

            sapCreditNote = alreadyPosted;
        }
        else
        {
            // The last point at which walking away costs nothing. Past it a credit note may exist in
            // SAP, and with ZIMRA, so nothing below runs on the caller's token: ASP.NET binds it to
            // HttpContext.RequestAborted, and a closed tab would otherwise abort the post — or, just
            // as bad, the save that is this side's only record of it.
            cancellationToken.ThrowIfCancellationRequested();

            _logger.LogInformation("Posting credit note to SAP for customer {CardCode}", request.CardCode);

            try
            {
                sapCreditNote = await _sapClient.CreateCreditNoteAsync(request, CancellationToken.None);
            }
            catch (Exception postFailure) when (
                request.SapReference is not null && !SapFailureClassifier.DefinitelyNotCommitted(postFailure))
            {
                // The post went out and we do not know whether SAP took it. It went out under a
                // reference, so ask — on CancellationToken.None, because the commonest reason to
                // need this lookup is the caller's token being cancelled.
                var recovered = await TryRecoverAfterFailedPostAsync(request.SapReference, postFailure);
                if (recovered is null)
                {
                    throw;
                }

                sapCreditNote = recovered;
            }
        }

        creditNote.SAPDocEntry = sapCreditNote.DocEntry;
        creditNote.SAPDocNum = sapCreditNote.DocNum;
        creditNote.Status = CreditNoteStatus.Approved; // Set to approved since it's now in SAP

        _logger.LogInformation("Credit note is in SAP. DocEntry: {DocEntry}, DocNum: {DocNum}",
            sapCreditNote.DocEntry, sapCreditNote.DocNum);

        // Saved before anything else is attempted with it, and this ordering is the point: the local
        // row is the only record on this side that the credit note exists. Fiscalising first meant a
        // failure — or a caller who hung up — between the post and the save left a credit note in
        // SAP, possibly already lodged with ZIMRA, and nothing here at all.
        _context.CreditNotes.Add(creditNote);
        await _context.SaveChangesAsync(CancellationToken.None);

        await ReturnRestockedUnitsToLedgerAsync(request, sapCreditNote.DocNum, CancellationToken.None);

        // FISCALISE after successful SAP posting
        FiscalizationResult? fiscalizationResult = null;

        // Why it is not fiscalised, for the person who raised it, who is otherwise told only that the credit
        // note was created. The detail still goes to the log and the incident.
        string? fiscalisationRefusal = null;
        string? fiscalisationErrorCode = null;
        try
        {
            // The number the device holds the reversed invoice's receipt under — its DocNum, or for a
            // sale fiscalised before SAP the sale's own reference. Never the DocEntry, which is what
            // this used to send.
            var original = await ResolveOriginalReceiptAsync(request);

            if (original.InvoiceNumber is { } originalInvoiceNumber)
            {
                var creditNoteDto = sapCreditNote.ToFiscalDocument(request.Reason);

                // Raised here, so the person who raised it is named; the platform would otherwise name
                // ShopInventory's own SAP account.
                var raisedBy = await FiscalReceiptOperatorLookup.ResolveAsync(
                    _context, userId, null, _logger, CancellationToken.None);

                fiscalizationResult = await _fiscalizationService.FiscalizeCreditNoteAsync(
                    creditNoteDto,
                    originalInvoiceNumber,
                    new CustomerFiscalDetails { CustomerName = sapCreditNote.CardName },
                    raisedBy,
                    CancellationToken.None);

                if (fiscalizationResult.Success)
                {
                    _logger.LogInformation(
                        "Credit note {DocNum} fiscalized successfully. QRCode: {HasQR}, ReceiptGlobalNo: {ReceiptNo}",
                        sapCreditNote.DocNum,
                        !string.IsNullOrEmpty(fiscalizationResult.QRCode),
                        fiscalizationResult.ReceiptGlobalNo);
                }
                else
                {
                    _logger.LogWarning(
                        "Credit note {DocNum} fiscalization failed: {Message}. Credit note was created in SAP.",
                        sapCreditNote.DocNum, fiscalizationResult.Message);

                    // A dry run is not a refusal: nothing was judged, and nothing need be put right.
                    if (!fiscalizationResult.Skipped)
                    {
                        fiscalisationRefusal = fiscalizationResult.MessageForUser()
                            ?? "Fiscalisation failed for the credit note.";
                        fiscalisationErrorCode = fiscalizationResult.ErrorCode;
                    }

                    await CaptureCreditNoteFiscalizationIncidentAsync(
                        creditNote.CreditNoteNumber,
                        sapCreditNote.DocNum,
                        request.CardCode,
                        fiscalizationResult.Message ?? "Fiscalisation failed for the credit note.",
                        CancellationToken.None);
                }
            }
            else
            {
                _logger.LogWarning(
                    "Not fiscalising credit note {DocNum}: {Refusal}",
                    sapCreditNote.DocNum,
                    original.Refusal);

                fiscalisationRefusal = $"It was not sent for fiscalisation: {original.Refusal}";

                await CaptureCreditNoteFiscalizationIncidentAsync(
                    creditNote.CreditNoteNumber,
                    sapCreditNote.DocNum,
                    request.CardCode,
                    $"Fiscalisation skipped: {original.Refusal}",
                    CancellationToken.None);
            }
        }
        catch (Exception fiscalEx)
        {
            _logger.LogError(fiscalEx,
                "Error during fiscalization of credit note {DocNum}. Credit note was created in SAP.",
                sapCreditNote.DocNum);

            fiscalisationRefusal = "Fiscalisation could not be completed. It has been logged for review.";

            await CaptureCreditNoteFiscalizationIncidentAsync(
                creditNote.CreditNoteNumber,
                sapCreditNote.DocNum,
                request.CardCode,
                fiscalEx.Message,
                CancellationToken.None);
        }

        try
        {
            await _projectionSyncService.UpsertAsync([sapCreditNote], CancellationToken.None);
        }
        catch (Exception projectionException)
        {
            // SAP and the operational credit-note record are authoritative. Projection repair is
            // best-effort here and the clustered sync job will reconcile it shortly.
            _logger.LogWarning(
                projectionException,
                "Failed to write through SAP credit note {DocEntry} to the local projection",
                sapCreditNote.DocEntry);
        }

        _logger.LogInformation("Created credit note {CreditNoteNumber} for customer {CardCode} with SAP DocEntry {DocEntry}",
            creditNoteNumber, request.CardCode, creditNote.SAPDocEntry);

        var created = MapToDto(creditNote);
        created.FiscalisationRefusal = fiscalisationRefusal;
        created.FiscalisationErrorCode = fiscalisationErrorCode;
        return created;
    }

    /// <summary>
    /// Refuses a credit note that would credit any line of the invoice past what SAP still holds open
    /// on it.
    /// </summary>
    /// <remarks>
    /// SAP keeps this ledger itself. A credit memo based on an invoice line lowers that line's
    /// <c>RemainingOpenQuantity</c> and closes the line at zero — this app's credit notes, which always
    /// carry BaseEntry and BaseLine, and one keyed in SAP with Copy From alike. So it counts a credit
    /// note this side never recorded, including one whose reply was lost. Measured on production on
    /// 2026-09-11 over eight invoices, partial credits among them: the quantity gone from each line was
    /// exactly what the credit memos based on it held.
    ///
    /// <para>The guard used to ask SAP for the credit notes raised against the invoice and total them.
    /// Service Layer cannot answer that — a <c>DocumentLines/any()</c> filter is a 400 — so the lookup
    /// was a stub that always answered "none", and the guard never refused anything. Not the local
    /// database either: its row is written after the SAP post, so a credit note whose reply was lost
    /// is not there.</para>
    ///
    /// <para>What it cannot see. A credit memo keyed in SAP without Copy From names no base line and
    /// moves nothing. And a cancelled credit memo was not seen to reopen its line (54134 against
    /// invoice 668096, with no replacement under its reference), so such a line stays refused for as
    /// long as SAP reports it closed.</para>
    ///
    /// <para>Fails closed. The invoice read already throws when SAP cannot be reached, and an invoice
    /// that comes back without its lines or their open quantities is refused, never read as open.</para>
    /// </remarks>
    private static void EnsureInvoiceLinesStillCreditable(Invoice sapInvoice, IEnumerable<CreateCreditNoteLineRequest> lines)
    {
        var invoiceLines = sapInvoice.DocumentLines ?? [];

        if (invoiceLines.Count == 0 || invoiceLines.Any(line => line.RemainingOpenQuantity is null))
        {
            throw new InvalidOperationException(
                $"What invoice #{sapInvoice.DocNum} has already been credited could not be read from SAP, so no further "
                + "credit note was raised against it. Try again shortly.");
        }

        var stillOpen = invoiceLines.ToDictionary(
            line => line.LineNum,
            line => line.LineStatus == "bost_Close" ? 0m : line.RemainingOpenQuantity!.Value);

        if (stillOpen.Values.All(open => open <= QuantityTolerance))
        {
            throw new InvalidOperationException(
                $"Invoice #{sapInvoice.DocNum} has already been fully credited. No additional credit note can be created.");
        }

        // Summed per invoice line: two credit lines against one invoice line draw on the same balance.
        var requested = new Dictionary<int, decimal>();
        foreach (var line in lines)
        {
            if (line.OriginalInvoiceLineId is not int lineNum || !stillOpen.ContainsKey(lineNum))
            {
                throw new InvalidOperationException(
                    $"Invoice #{sapInvoice.DocNum} has no line for item {line.ItemCode}, so it cannot be credited against it.");
            }

            requested[lineNum] = requested.GetValueOrDefault(lineNum) + line.Quantity;
        }

        foreach (var (lineNum, quantity) in requested)
        {
            var open = stillOpen[lineNum];
            if (quantity <= open + QuantityTolerance)
            {
                continue;
            }

            var itemCode = invoiceLines.First(line => line.LineNum == lineNum).ItemCode;
            throw new InvalidOperationException(open <= QuantityTolerance
                ? $"Invoice #{sapInvoice.DocNum} line {lineNum} ({itemCode}) has already been fully credited."
                : $"Requested quantity {quantity:0.####} of {itemCode} exceeds the {open:0.####} still creditable on invoice #{sapInvoice.DocNum} line {lineNum}.");
        }
    }

    /// <summary>
    /// Refuses a credit worth more than the whole invoice, both in the invoice's own currency. A ceiling on value
    /// alone: what has already been credited is counted per line, by <see cref="EnsureInvoiceLinesStillCreditable"/>.
    /// </summary>
    /// <remarks>
    /// The credit is priced in the invoice's currency, and SAP's <c>DocTotal</c> is US dollars whatever that is.
    /// Comparing the two refused every full cancellation of a ZiG invoice, and any credit past a thirtieth of one.
    ///
    /// <para>Fails closed where the two cannot be put in one currency, because what passes here is posted to SAP
    /// and filed with ZIMRA and neither can be undone:</para>
    /// <list type="bullet">
    /// <item>SAP sent no total in the invoice's currency. The dollar total is no ceiling on a ZiG credit, and a rate
    /// from anywhere else would be a guess.</item>
    /// <item>SAP holds a credited line's price in dollars on a ZiG invoice. The credit memo's payload names no
    /// currency for a line's price, so whether SAP would read it as dollars or ZiG is not known.</item>
    /// </list>
    /// </remarks>
    private static void EnsureWithinInvoiceTotal(Invoice sapInvoice, IReadOnlyCollection<CreateCreditNoteLineRequest> lines)
    {
        var currency = string.IsNullOrWhiteSpace(sapInvoice.DocCurrency) ? "USD" : sapInvoice.DocCurrency;

        if (SapDocumentAmounts.DocTotalIn(currency, sapInvoice) is not { } invoiceTotal)
        {
            throw new InvalidOperationException(
                $"SAP gave no {currency} total for invoice #{sapInvoice.DocNum}, so the credit could not be checked "
                + "against it and no credit note was raised. Try again shortly, or raise the credit note in SAP.");
        }

        if (!CurrencyTaxCodes.IsUsd(currency))
        {
            var credited = lines.Select(line => line.OriginalInvoiceLineId).ToHashSet();
            var pricedOtherwise = sapInvoice.DocumentLines?.FirstOrDefault(line =>
                credited.Contains(line.LineNum) && !IsPricedInInvoiceCurrency(sapInvoice, line));

            if (pricedOtherwise is not null)
            {
                throw new InvalidOperationException(
                    $"{pricedOtherwise.ItemCode} on invoice #{sapInvoice.DocNum} is not priced in {currency}, so it could "
                    + "be credited at the wrong amount. No credit note was raised. Raise it in SAP instead.");
            }
        }

        var requestedCreditAmount = CalculateCreditNoteRequestTotal(lines);
        if (requestedCreditAmount > invoiceTotal + CreditAmountTolerance)
        {
            throw new InvalidOperationException(
                $"Requested credit amount {requestedCreditAmount:N2} {currency} exceeds the {invoiceTotal:N2} {currency} total of invoice #{sapInvoice.DocNum}.");
        }
    }

    private static bool IsPricedInInvoiceCurrency(Invoice invoice, InvoiceLine line) =>
        SapDocumentAmounts.LineTotal(invoice, line) is { } foreignTotal
        && SapDocumentAmounts.IsPriceInDocumentCurrency(
            line.UnitPrice * line.Quantity * (1 - line.DiscountPercent / 100), foreignTotal, line.LineTotal);

    /// <summary>
    /// The local row for a credit note SAP already holds, if an earlier attempt got that far.
    /// </summary>
    /// <remarks>
    /// Adopting without this would insert a second local row for one SAP document, which is a
    /// quieter fault than the duplicate it exists to prevent: two credit note numbers, one document,
    /// and every local total counting it twice.
    /// </remarks>
    private async Task<CreditNoteEntity?> FindLocalCreditNoteAsync(int sapDocEntry, CancellationToken cancellationToken)
        => await _context.CreditNotes
            .Include(c => c.Lines)
            .Include(c => c.CreatedByUser)
            .Include(c => c.ApprovedByUser)
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.SAPDocEntry == sapDocEntry, cancellationToken);

    /// <summary>
    /// The number the fiscal device holds the reversed invoice's receipt under.
    /// </summary>
    /// <remarks>
    /// See <see cref="CreditNoteOriginalReceipt"/>. The invoice is read from SAP even when the request
    /// already carries its DocNum: its remarks say whether it was reposted after the SAP update, and a
    /// repost's receipt is not filed under this number at all. The request cannot be asked — it is the
    /// caller's word. An invoice that cannot be read is refused, not fiscalised blind; the credit note
    /// is already in SAP, and a person can fiscalise it from the incident. On
    /// <see cref="CancellationToken.None"/>, like everything after the post.
    /// </remarks>
    private async Task<CreditNoteOriginalReceiptNumber> ResolveOriginalReceiptAsync(CreateCreditNoteRequest request)
    {
        Invoice? invoice = null;

        if (request.OriginalInvoiceDocEntry is > 0)
        {
            invoice = await _sapClient.GetInvoiceByDocEntryAsync(
                request.OriginalInvoiceDocEntry.Value, CancellationToken.None);
        }
        else if (request.OriginalInvoiceDocNum is > 0)
        {
            invoice = (await _sapClient.GetInvoicesByDocNumsAsync(
                [request.OriginalInvoiceDocNum.Value], CancellationToken.None)).FirstOrDefault();
        }

        if (invoice is null)
        {
            return CreditNoteOriginalReceiptNumber.Refused(
                request.OriginalInvoiceDocEntry is > 0
                    ? $"invoice DocEntry {request.OriginalInvoiceDocEntry} could not be read from SAP, so the receipt it reverses cannot be found."
                    : request.OriginalInvoiceDocNum is > 0
                        ? $"invoice {request.OriginalInvoiceDocNum} could not be read from SAP, so the receipt it reverses cannot be found."
                        : "the credit note does not reference an original invoice.");
        }

        return await CreditNoteOriginalReceipt.ResolveAsync(
            _context, invoice.DocNum, invoice.Comments, _fiscalisationSettings, CancellationToken.None);
    }

    /// <summary>
    /// Looks for a credit note a failed post may still have created.
    /// </summary>
    /// <remarks>
    /// On <see cref="CancellationToken.None"/>: the commonest reason to need this is the caller's
    /// token being cancelled, so passing it would abort the very question being asked. Swallows its
    /// own failure — the original error is the one worth surfacing, and an unanswerable lookup
    /// changes nothing about what happens next.
    /// </remarks>
    private async Task<SAPCreditNote?> TryRecoverAfterFailedPostAsync(string reference, Exception cause)
    {
        try
        {
            var recovered = await _sapClient.GetCreditNoteByReferenceAsync(reference, CancellationToken.None);

            if (recovered is not null)
            {
                _logger.LogWarning(
                    cause,
                    "Posting credit note '{Reference}' reported a failure but SAP holds DocEntry {DocEntry}; adopting it.",
                    reference,
                    recovered.DocEntry);
            }

            return recovered;
        }
        catch (Exception lookupFailure)
        {
            _logger.LogError(
                lookupFailure,
                "Could not check whether credit note '{Reference}' reached SAP after a failed post.",
                reference);
            return null;
        }
    }

    public async Task<CreditNoteDto> CreateFromInvoiceAsync(int invoiceId, List<CreateCreditNoteLineRequest> lines,
        string reason, Guid userId, string? clientRequestId = null, CancellationToken cancellationToken = default)
    {
        // Always fetch from SAP to get batch numbers for batch-managed items
        _logger.LogInformation("Fetching invoice {InvoiceId} from SAP for credit note creation", invoiceId);

        Invoice? sapInvoice;
        try
        {
            sapInvoice = await _sapClient.GetInvoiceByDocEntryAsync(invoiceId, cancellationToken);

            if (sapInvoice == null)
            {
                _logger.LogWarning("Invoice {InvoiceId} not found in SAP", invoiceId);
                throw new InvalidOperationException($"Invoice with DocEntry {invoiceId} not found in SAP Business One");
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            _logger.LogError(ex, "Error fetching invoice {InvoiceId} from SAP", invoiceId);
            throw new InvalidOperationException($"Failed to fetch invoice {invoiceId} from SAP: {ex.Message}");
        }

        _logger.LogInformation("Found invoice {InvoiceId} in SAP with CardCode {CardCode}, Lines: {LineCount}",
            invoiceId, sapInvoice.CardCode, sapInvoice.DocumentLines?.Count ?? 0);

        // Log invoice lines for debugging
        if (sapInvoice.DocumentLines != null)
        {
            foreach (var invLine in sapInvoice.DocumentLines)
            {
                _logger.LogInformation("Invoice line {LineNum}: Item={ItemCode}, Qty={Qty}, BatchCount={BatchCount}",
                    invLine.LineNum, invLine.ItemCode, invLine.Quantity, invLine.BatchNumbers?.Count ?? 0);

                if (invLine.BatchNumbers != null)
                {
                    foreach (var batch in invLine.BatchNumbers)
                    {
                        _logger.LogInformation("  Batch: {BatchNumber}, Qty={Qty}", batch.BatchNumber, batch.Quantity);
                    }
                }
            }
        }

        // Try to find local invoice ID for FK reference
        var localInvoice = await _context.Invoices
            .FirstOrDefaultAsync(i => i.SAPDocEntry == invoiceId, cancellationToken);

        // Enrich credit note lines with batch numbers from original invoice
        var enrichedLines = new List<CreateCreditNoteLineRequest>();
        foreach (var line in lines)
        {
            _logger.LogInformation("Processing credit line: Item={ItemCode}, OriginalLineId={LineId}",
                line.ItemCode, line.OriginalInvoiceLineId);

            // Match by LineNum first, then fallback to ItemCode
            var invoiceLine = sapInvoice.DocumentLines?.FirstOrDefault(l => l.LineNum == line.OriginalInvoiceLineId);

            if (invoiceLine == null)
            {
                // Fallback: match by ItemCode when LineNum doesn't match
                invoiceLine = sapInvoice.DocumentLines?.FirstOrDefault(l =>
                    string.Equals(l.ItemCode, line.ItemCode, StringComparison.OrdinalIgnoreCase));

                if (invoiceLine != null)
                {
                    _logger.LogInformation("Matched invoice line by ItemCode {ItemCode} (LineNum {OriginalLineId} not found, using LineNum {MatchedLineNum})",
                        line.ItemCode, line.OriginalInvoiceLineId, invoiceLine.LineNum);
                    // Update the line reference to the matched line
                    line.OriginalInvoiceLineId = invoiceLine.LineNum;
                }
                else
                {
                    _logger.LogWarning("Could not find invoice line for item {ItemCode} (LineNum={LineNum}). Available lines: {AvailableLines}",
                        line.ItemCode, line.OriginalInvoiceLineId,
                        string.Join(", ", sapInvoice.DocumentLines?.Select(l => $"{l.LineNum}:{l.ItemCode}") ?? Array.Empty<string>()));
                }
            }

            var enrichedLine = new CreateCreditNoteLineRequest
            {
                ItemCode = line.ItemCode,
                ItemDescription = line.ItemDescription ?? invoiceLine?.ItemDescription,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                DiscountPercent = line.DiscountPercent,
                TaxPercent = line.TaxPercent,
                WarehouseCode = line.WarehouseCode ?? invoiceLine?.WarehouseCode,
                ReturnReason = line.ReturnReason,
                BatchNumber = line.BatchNumber,
                OriginalInvoiceLineId = line.OriginalInvoiceLineId
            };

            // Copy batch numbers from the original invoice line
            if (invoiceLine?.BatchNumbers != null && invoiceLine.BatchNumbers.Any())
            {
                var batchesWithNumbers = invoiceLine.BatchNumbers
                    .Where(b => !string.IsNullOrEmpty(b.BatchNumber))
                    .ToList();

                if (batchesWithNumbers.Any())
                {
                    // Scale batch quantities proportionally if partial return
                    var originalQty = invoiceLine.Quantity;
                    var returnQty = line.Quantity;
                    var ratio = originalQty != 0 ? returnQty / originalQty : 1m;

                    enrichedLine.BatchNumbers = batchesWithNumbers
                        .Select(b => new CreditNoteBatchRequest
                        {
                            BatchNumber = b.BatchNumber,
                            Quantity = Math.Round(b.Quantity * ratio, 4)
                        })
                        .ToList();

                    _logger.LogInformation("Added {BatchCount} batch numbers to credit note line for item {ItemCode}: {Batches}",
                        enrichedLine.BatchNumbers.Count, line.ItemCode,
                        string.Join(", ", enrichedLine.BatchNumbers.Select(b => $"{b.BatchNumber}:{b.Quantity}")));
                }
                else
                {
                    _logger.LogWarning("Invoice line {LineNum} for item {ItemCode} has BatchNumbers collection but all entries have empty batch numbers",
                        invoiceLine.LineNum, line.ItemCode);
                }
            }
            else
            {
                _logger.LogWarning("No batch numbers found for item {ItemCode} on invoice line {LineNum}. BatchNumbers is {State}",
                    line.ItemCode, line.OriginalInvoiceLineId,
                    invoiceLine?.BatchNumbers == null ? "null" : "empty");
            }

            enrichedLines.Add(enrichedLine);
        }

        // After the matching above, which settles the invoice line each credit line is based on.
        EnsureInvoiceLinesStillCreditable(sapInvoice, enrichedLines);

        EnsureWithinInvoiceTotal(sapInvoice, enrichedLines);

        var request = new CreateCreditNoteRequest
        {
            CardCode = sapInvoice.CardCode ?? "",
            CardName = sapInvoice.CardName,
            Type = CreditNoteType.Return,
            OriginalInvoiceId = localInvoice?.Id, // Local DB ID (null if not found locally)
            OriginalInvoiceDocEntry = sapInvoice.DocEntry, // SAP DocEntry for reference
            OriginalInvoiceDocNum = sapInvoice.DocNum, // what the invoice's fiscal receipt is filed under
            Reason = reason,
            Currency = sapInvoice.DocCurrency,
            RestockItems = true,
            // Carried through so this route's credit notes get the same SAP reference, and the same
            // recovery from a lost reply, as one raised directly.
            ClientRequestId = clientRequestId,
            Lines = enrichedLines
        };

        // A van, shop or vending invoice is credited on the day it was posted, whichever page raises
        // the credit. Anything else keeps today.
        if (await CreditMemoPostingDate.IsVanShopOrVendingInvoiceAsync(_context, sapInvoice.DocEntry, cancellationToken))
        {
            request.PostingDate = CreditMemoPostingDate.OfInvoice(sapInvoice);
        }

        return await CreateAsync(request, userId, cancellationToken);
    }

    public async Task<CreditNoteDto> UpdateStatusAsync(int id, CreditNoteStatus status, Guid userId, CancellationToken cancellationToken = default)
    {
        var creditNote = await _context.CreditNotes
            .Include(c => c.Lines)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

        if (creditNote == null)
            throw new InvalidOperationException($"Credit note with ID {id} not found");

        creditNote.Status = status;
        creditNote.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);
        return MapToDto(creditNote);
    }

    public async Task<CreditNoteDto> ApproveAsync(int id, Guid userId, CancellationToken cancellationToken = default)
    {
        var creditNote = await _context.CreditNotes
            .Include(c => c.Lines)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

        if (creditNote == null)
            throw new InvalidOperationException($"Credit note with ID {id} not found");

        if (creditNote.Status != CreditNoteStatus.Pending)
            throw new InvalidOperationException("Only pending credit notes can be approved");

        creditNote.Status = CreditNoteStatus.Approved;
        creditNote.ApprovedByUserId = userId;
        creditNote.ApprovedDate = DateTime.UtcNow;
        creditNote.UpdatedAt = DateTime.UtcNow;

        // Process restocking if enabled
        if (creditNote.RestockItems)
        {
            foreach (var line in creditNote.Lines.Where(l => !l.IsRestocked))
            {
                // Update product stock
                var product = await _context.Products
                    .FirstOrDefaultAsync(p => p.ItemCode == line.ItemCode, cancellationToken);

                if (product != null)
                {
                    product.QuantityOnStock += line.Quantity;
                    line.IsRestocked = true;
                }
            }
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Approved credit note {CreditNoteNumber}", creditNote.CreditNoteNumber);
        return MapToDto(creditNote);
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var creditNote = await _context.CreditNotes.FindAsync(new object[] { id }, cancellationToken);
        if (creditNote == null)
            return false;

        if (creditNote.Status != CreditNoteStatus.Draft && creditNote.Status != CreditNoteStatus.Cancelled)
            throw new InvalidOperationException("Only draft or cancelled credit notes can be deleted");

        _context.CreditNotes.Remove(creditNote);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<string> GenerateCreditNoteNumberAsync(CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.ToString("yyyyMMdd");
        var prefix = $"CN-{today}-";

        var lastCreditNote = await _context.CreditNotes
            .Where(c => c.CreditNoteNumber.StartsWith(prefix))
            .OrderByDescending(c => c.CreditNoteNumber.Length)
            .ThenByDescending(c => c.CreditNoteNumber)
            .FirstOrDefaultAsync(cancellationToken);

        var sequence = 1L;
        if (lastCreditNote != null)
        {
            var lastSequence = lastCreditNote.CreditNoteNumber.Replace(prefix, "");
            if (long.TryParse(lastSequence, out var parsed))
                sequence = parsed + 1;
        }

        return $"{prefix}{sequence:D4}";
    }

    private static CreditNoteDto MapToDto(CreditNoteEntity entity)
    {
        return new CreditNoteDto
        {
            Id = entity.Id,
            SAPDocEntry = entity.SAPDocEntry,
            SAPDocNum = entity.SAPDocNum,
            CreditNoteNumber = entity.CreditNoteNumber,
            CreditNoteDate = entity.CreditNoteDate,
            CardCode = entity.CardCode,
            CardName = entity.CardName,
            Type = entity.Type,
            Status = entity.Status,
            OriginalInvoiceId = entity.OriginalInvoiceId,
            OriginalInvoiceDocEntry = entity.OriginalInvoiceDocEntry,
            OriginalInvoiceSAPDocEntry = entity.OriginalInvoice?.SAPDocEntry,
            OriginalInvoiceSAPDocNum = entity.OriginalInvoice?.SAPDocNum,
            Reason = entity.Reason,
            Comments = entity.Comments,
            Currency = entity.Currency,
            ExchangeRate = entity.ExchangeRate,
            SubTotal = entity.SubTotal,
            TaxAmount = entity.TaxAmount,
            DocTotal = entity.DocTotal,
            AppliedAmount = entity.AppliedAmount,
            Balance = entity.Balance,
            RestockItems = entity.RestockItems,
            RestockWarehouseCode = entity.RestockWarehouseCode,
            CreatedByUserId = entity.CreatedByUserId,
            CreatedByUserName = entity.CreatedByUser?.Username,
            ApprovedByUserId = entity.ApprovedByUserId,
            ApprovedByUserName = entity.ApprovedByUser?.Username,
            ApprovedDate = entity.ApprovedDate,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt,
            IsSynced = entity.IsSynced,
            Lines = entity.Lines.Select(l => new CreditNoteLineDto
            {
                Id = l.Id,
                LineNum = l.LineNum,
                ItemCode = l.ItemCode,
                ItemDescription = l.ItemDescription,
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                DiscountPercent = l.DiscountPercent,
                TaxPercent = l.TaxPercent,
                LineTotal = l.LineTotal,
                WarehouseCode = l.WarehouseCode,
                ReturnReason = l.ReturnReason,
                BatchNumber = l.BatchNumber,
                IsRestocked = l.IsRestocked
            }).ToList()
        };
    }

    private static CreditNoteDto MapFromSAP(SAPCreditNote sap)
    {
        DateTime.TryParse(sap.DocDate, out var docDate);
        var originalInvoiceDocEntry = ResolveOriginalInvoiceDocEntry(sap);

        return new CreditNoteDto
        {
            Id = sap.DocEntry,
            SAPDocEntry = sap.DocEntry,
            SAPDocNum = sap.DocNum,
            CreditNoteNumber = $"SAP-CN-{sap.DocNum}",
            CreditNoteDate = docDate,
            CardCode = sap.CardCode ?? string.Empty,
            CardName = sap.CardName,
            Type = CreditNoteType.Return, // Default type for SAP credit notes
            Status = MapSAPStatusToLocal(sap.DocumentStatus, sap.Cancelled),
            OriginalInvoiceDocEntry = originalInvoiceDocEntry,
            OriginalInvoiceSAPDocEntry = originalInvoiceDocEntry,
            Reason = sap.Comments,
            Comments = sap.Comments,
            Currency = sap.DocCurrency,
            ExchangeRate = 1,
            SubTotal = sap.DocTotal - sap.VatSum,
            TaxAmount = sap.VatSum,
            DocTotal = sap.DocTotal,
            AppliedAmount = 0,
            Balance = sap.DocTotal,
            IsSynced = true,
            Lines = sap.DocumentLines?.Select(l => new CreditNoteLineDto
            {
                LineNum = l.LineNum,
                ItemCode = l.ItemCode ?? string.Empty,
                ItemDescription = l.ItemDescription,
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                DiscountPercent = l.DiscountPercent ?? 0,
                TaxCode = l.TaxCode,
                LineTotal = l.LineTotal,
                WarehouseCode = l.WarehouseCode,
                IsRestocked = false
            }).ToList() ?? new List<CreditNoteLineDto>()
        };
    }

    private static int? ResolveOriginalInvoiceDocEntry(SAPCreditNote sap)
        => sap.BaseEntry
        ?? sap.DocumentLines?
            .FirstOrDefault(line => line.BaseType == 13 && line.BaseEntry.HasValue)
            ?.BaseEntry;

    private static DateTime? NormalizeUtcDateStart(DateTime? value)
    {
        if (!value.HasValue)
            return null;

        return DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Utc);
    }

    private static DateTime? NormalizeUtcDateExclusiveEnd(DateTime? value)
    {
        if (!value.HasValue)
            return null;

        return DateTime.SpecifyKind(value.Value.Date.AddDays(1), DateTimeKind.Utc);
    }

    private static CreditNoteStatus MapSAPStatusToLocal(string? documentStatus, string? cancelled)
    {
        if (cancelled == "tYES")
            return CreditNoteStatus.Cancelled;

        return documentStatus switch
        {
            "bost_Open" => CreditNoteStatus.Approved,
            "bost_Close" => CreditNoteStatus.Applied,
            _ => CreditNoteStatus.Draft
        };
    }

    private static decimal CalculateCreditNoteRequestTotal(IEnumerable<CreateCreditNoteLineRequest> lines)
    {
        return lines.Sum(line =>
        {
            var lineTotal = line.Quantity * line.UnitPrice * (1 - line.DiscountPercent / 100);
            var lineTax = lineTotal * line.TaxPercent / 100;
            return lineTotal + lineTax;
        });
    }

    private Task CaptureCreditNoteFiscalizationIncidentAsync(
        string reference,
        int? sapDocNum,
        string cardCode,
        string message,
        CancellationToken cancellationToken)
        => Features.CreditNotes.CreditNoteFiscalisationIncidents.CaptureAsync(
            _context, _logger, reference, sapDocNum, cardCode, message, cancellationToken);

}
