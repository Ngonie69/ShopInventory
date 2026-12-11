using Microsoft.EntityFrameworkCore;
using Npgsql;
using ShopInventory.Common.Validation;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Services;

public class QuotationService : IQuotationService
{
    private const int MaxCommentsLength = 2000;
    private const int MaxCreateQuotationAttempts = 5;
    private const string DefaultQuotationOrigin = "Web";

    private readonly ApplicationDbContext _context;
    private readonly ISAPServiceLayerClient _sapClient;
    private readonly ILogger<QuotationService> _logger;

    public QuotationService(ApplicationDbContext context, ISAPServiceLayerClient sapClient, ILogger<QuotationService> logger)
    {
        _context = context;
        _sapClient = sapClient;
        _logger = logger;
    }

    public async Task<QuotationDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var quotation = await _context.Quotations
            .Include(q => q.Lines)
            .Include(q => q.CreatedByUser)
            .Include(q => q.ApprovedByUser)
            .AsNoTracking()
            .FirstOrDefaultAsync(q => q.Id == id, cancellationToken);

        return quotation == null ? null : MapToDto(quotation);
    }

    public async Task<QuotationDto?> GetByQuotationNumberAsync(string quotationNumber, CancellationToken cancellationToken = default)
    {
        var quotation = await _context.Quotations
            .Include(q => q.Lines)
            .Include(q => q.CreatedByUser)
            .Include(q => q.ApprovedByUser)
            .AsNoTracking()
            .FirstOrDefaultAsync(q => q.QuotationNumber == quotationNumber, cancellationToken);

        return quotation == null ? null : MapToDto(quotation);
    }

    public async Task<QuotationListResponseDto> GetAllAsync(int page, int pageSize, QuotationStatus? status = null,
        string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        // No Include(q => q.Lines): the list renders header fields only, and the totals it shows are
        // stored on the header. Callers that need the lines (the detail drawer, repricing) read the
        // quotation back through GetByIdAsync.
        var query = _context.Quotations
            .Include(q => q.CreatedByUser)
            .AsNoTracking()
            .AsQueryable();

        if (status.HasValue)
            query = query.Where(q => q.Status == status.Value);

        if (!string.IsNullOrEmpty(cardCode))
            query = query.Where(q => q.CardCode == cardCode);

        if (fromDate.HasValue)
            query = query.Where(q => q.QuotationDate >= fromDate.Value);

        if (toDate.HasValue)
            query = query.Where(q => q.QuotationDate <= toDate.Value);

        var totalCount = await query.CountAsync(cancellationToken);
        var quotations = await query
            .OrderByDescending(q => q.QuotationDate)
            .ThenByDescending(q => q.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new QuotationListResponseDto
        {
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling(totalCount / (double)pageSize),
            Quotations = quotations.Select(MapToDto).ToList()
        };
    }

    public async Task<QuotationDto> CreateAsync(CreateQuotationRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        await ValidateAndNormalizeQuotationRequestAsync(request, cancellationToken);

        var clientRequestId = NormalizeClientRequestId(request.ClientRequestId);
        if (!string.IsNullOrWhiteSpace(clientRequestId))
        {
            var existingQuotation = await _context.Quotations
                .AsNoTracking()
                .Include(q => q.Lines)
                .Include(q => q.CreatedByUser)
                .Include(q => q.ApprovedByUser)
                .FirstOrDefaultAsync(q => q.ClientRequestId == clientRequestId, cancellationToken);

            if (existingQuotation != null)
            {
                return MapToDto(existingQuotation);
            }
        }

        var creator = await _context.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.FirstName, u.LastName, u.Username })
            .FirstOrDefaultAsync(cancellationToken);

        var creatorName = ResolveUserDisplayName(creator?.FirstName, creator?.LastName, creator?.Username);
        var quotationOrigin = NormalizeQuotationOrigin(request.Source);
        var createdAtUtc = DateTime.UtcNow;
        var createdAtCat = AuditService.ToCAT(createdAtUtc);
        var externalOrderNumber = string.IsNullOrWhiteSpace(clientRequestId) ? null : clientRequestId;

        for (var attempt = 1; attempt <= MaxCreateQuotationAttempts; attempt++)
        {
            var quotationNumber = await GenerateQuotationNumberAsync(cancellationToken);
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

            try
            {
                var createRemark = $"Created by {creatorName} on {createdAtCat:dd MMM yyyy HH:mm} CAT. Origin: {quotationOrigin}.";
                var (comments, commentsWereTrimmed) = AppendCommentWithinLimit(request.Comments, createRemark);
                if (commentsWereTrimmed)
                {
                    _logger.LogWarning(
                        "Trimmed quotation {QuotationNumber} comments during create to stay within the {MaxCommentsLength}-character limit.",
                        quotationNumber,
                        MaxCommentsLength);
                }

                var quotation = new QuotationEntity
                {
                    QuotationNumber = quotationNumber,
                    QuotationDate = createdAtUtc,
                    ValidUntil = request.ValidUntil.HasValue
                        ? DateTime.SpecifyKind(request.ValidUntil.Value, DateTimeKind.Utc)
                        : createdAtUtc.AddDays(30),
                    CardCode = request.CardCode,
                    CardName = request.CardName,
                    CustomerRefNo = request.CustomerRefNo,
                    ContactPerson = request.ContactPerson,
                    Comments = comments,
                    TermsAndConditions = request.TermsAndConditions,
                    SalesPersonCode = request.SalesPersonCode,
                    SalesPersonName = request.SalesPersonName,
                    Currency = request.Currency!,
                    DiscountPercent = request.DiscountPercent,
                    ShipToAddress = request.ShipToAddress,
                    BillToAddress = request.BillToAddress,
                    WarehouseCode = request.WarehouseCode,
                    ClientRequestId = clientRequestId,
                    CreatedByUserId = userId,
                    ApprovedByUserId = userId,
                    ApprovedDate = createdAtUtc,
                    CreatedAt = createdAtUtc,
                    UpdatedAt = createdAtUtc,
                    Status = QuotationStatus.Approved
                };

                decimal subTotal = 0;
                decimal taxAmount = 0;
                int lineNum = 0;

                foreach (var lineRequest in request.Lines)
                {
                    var lineTotal = lineRequest.Quantity * lineRequest.UnitPrice * (1 - lineRequest.DiscountPercent / 100);
                    var lineTax = lineTotal * lineRequest.TaxPercent / 100;

                    var line = new QuotationLineEntity
                    {
                        LineNum = lineNum++,
                        ItemCode = lineRequest.ItemCode,
                        ItemDescription = lineRequest.ItemDescription,
                        Quantity = lineRequest.Quantity,
                        UnitPrice = lineRequest.UnitPrice,
                        DiscountPercent = lineRequest.DiscountPercent,
                        TaxPercent = lineRequest.TaxPercent,
                        LineTotal = lineTotal,
                        WarehouseCode = lineRequest.WarehouseCode ?? request.WarehouseCode,
                        UoMCode = lineRequest.UoMCode
                    };

                    quotation.Lines.Add(line);
                    subTotal += lineTotal;
                    taxAmount += lineTax;
                }

                quotation.SubTotal = subTotal;
                quotation.TaxAmount = taxAmount;
                quotation.DiscountAmount = subTotal * request.DiscountPercent / 100;
                quotation.DocTotal = subTotal - quotation.DiscountAmount + taxAmount;

                _context.Quotations.Add(quotation);
                await _context.SaveChangesAsync(cancellationToken);

                var sapQuotation = await _sapClient.CreateQuotationAsync(
                    quotation,
                    externalOrderNumber ?? quotationNumber,
                    cancellationToken);

                quotation.SAPDocEntry = sapQuotation.DocEntry;
                quotation.SAPDocNum = sapQuotation.DocNum;
                quotation.IsSynced = true;
                quotation.SyncError = null;
                quotation.UpdatedAt = DateTime.UtcNow;

                await _context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                _logger.LogInformation(
                    "Created quotation {QuotationNumber} for customer {CardCode} and posted to SAP as DocEntry={DocEntry}, DocNum={DocNum}",
                    quotationNumber,
                    request.CardCode,
                    quotation.SAPDocEntry,
                    quotation.SAPDocNum);

                return MapToDto(quotation);
            }
            catch (DbUpdateException ex) when (IsDuplicateClientRequestId(ex) && !string.IsNullOrWhiteSpace(clientRequestId))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                _context.ChangeTracker.Clear();

                var existingQuotation = await _context.Quotations
                    .AsNoTracking()
                    .Include(q => q.Lines)
                    .Include(q => q.CreatedByUser)
                    .Include(q => q.ApprovedByUser)
                    .FirstOrDefaultAsync(q => q.ClientRequestId == clientRequestId, CancellationToken.None);

                if (existingQuotation != null)
                    return MapToDto(existingQuotation);

                throw;
            }
            catch (DbUpdateException ex) when (IsDuplicateQuotationNumber(ex) && attempt < MaxCreateQuotationAttempts)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                _context.ChangeTracker.Clear();

                _logger.LogWarning(
                    ex,
                    "Quotation number collision while creating quotation for customer {CardCode}. Retrying attempt {Attempt} of {MaxAttempts}.",
                    request.CardCode,
                    attempt,
                    MaxCreateQuotationAttempts);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }

        throw new InvalidOperationException("Failed to create quotation after retrying quotation number generation.");
    }

    public async Task<QuotationDto> UpdateAsync(int id, CreateQuotationRequest request, CancellationToken cancellationToken = default)
    {
        await ValidateAndNormalizeQuotationRequestAsync(request, cancellationToken);

        var quotation = await _context.Quotations
            .Include(q => q.Lines)
            .FirstOrDefaultAsync(q => q.Id == id, cancellationToken);

        if (quotation == null)
            throw new InvalidOperationException($"Quotation with ID {id} not found");

        if (quotation.Status != QuotationStatus.Draft)
            throw new InvalidOperationException("Only draft quotations can be edited");

        quotation.ValidUntil = request.ValidUntil.HasValue
            ? DateTime.SpecifyKind(request.ValidUntil.Value, DateTimeKind.Utc)
            : quotation.ValidUntil;
        quotation.CardCode = request.CardCode;
        quotation.CardName = request.CardName;
        quotation.CustomerRefNo = request.CustomerRefNo;
        quotation.ContactPerson = request.ContactPerson;
        quotation.Comments = request.Comments;
        quotation.TermsAndConditions = request.TermsAndConditions;
        quotation.SalesPersonCode = request.SalesPersonCode;
        quotation.SalesPersonName = request.SalesPersonName;
        quotation.Currency = request.Currency!;
        quotation.DiscountPercent = request.DiscountPercent;
        quotation.ShipToAddress = request.ShipToAddress;
        quotation.BillToAddress = request.BillToAddress;
        quotation.WarehouseCode = request.WarehouseCode;
        quotation.UpdatedAt = DateTime.UtcNow;

        // Remove existing lines and add new ones
        _context.QuotationLines.RemoveRange(quotation.Lines);
        quotation.Lines.Clear();

        decimal subTotal = 0;
        decimal taxAmount = 0;
        int lineNum = 0;

        foreach (var lineRequest in request.Lines)
        {
            var lineTotal = lineRequest.Quantity * lineRequest.UnitPrice * (1 - lineRequest.DiscountPercent / 100);
            var lineTax = lineTotal * lineRequest.TaxPercent / 100;

            var line = new QuotationLineEntity
            {
                LineNum = lineNum++,
                ItemCode = lineRequest.ItemCode,
                ItemDescription = lineRequest.ItemDescription,
                Quantity = lineRequest.Quantity,
                UnitPrice = lineRequest.UnitPrice,
                DiscountPercent = lineRequest.DiscountPercent,
                TaxPercent = lineRequest.TaxPercent,
                LineTotal = lineTotal,
                WarehouseCode = lineRequest.WarehouseCode ?? request.WarehouseCode,
                UoMCode = lineRequest.UoMCode
            };

            quotation.Lines.Add(line);
            subTotal += lineTotal;
            taxAmount += lineTax;
        }

        quotation.SubTotal = subTotal;
        quotation.TaxAmount = taxAmount;
        quotation.DiscountAmount = subTotal * request.DiscountPercent / 100;
        quotation.DocTotal = subTotal - quotation.DiscountAmount + taxAmount;

        await _context.SaveChangesAsync(cancellationToken);
        return MapToDto(quotation);
    }

    public async Task<QuotationDto> UpdateStatusAsync(int id, QuotationStatus status, Guid userId, string? comments = null, CancellationToken cancellationToken = default)
    {
        var quotation = await _context.Quotations
            .Include(q => q.Lines)
            .FirstOrDefaultAsync(q => q.Id == id, cancellationToken);

        if (quotation == null)
            throw new InvalidOperationException($"Quotation with ID {id} not found");

        quotation.Status = status;
        quotation.UpdatedAt = DateTime.UtcNow;

        if (!string.IsNullOrEmpty(comments))
            quotation.Comments = (quotation.Comments ?? "") + $"\n[{DateTime.UtcNow:yyyy-MM-dd HH:mm}] Status changed to {status}: {comments}";

        await _context.SaveChangesAsync(cancellationToken);
        return MapToDto(quotation);
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var quotation = await _context.Quotations.FindAsync(new object[] { id }, cancellationToken);
        if (quotation == null)
            return false;

        if (quotation.Status != QuotationStatus.Draft && quotation.Status != QuotationStatus.Cancelled)
            throw new InvalidOperationException("Only draft or cancelled quotations can be deleted");

        _context.Quotations.Remove(quotation);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<QuotationDto> ApproveAsync(int id, Guid userId, CancellationToken cancellationToken = default)
    {
        var quotation = await _context.Quotations
            .Include(q => q.Lines)
            .FirstOrDefaultAsync(q => q.Id == id, cancellationToken);

        if (quotation == null)
            throw new InvalidOperationException($"Quotation with ID {id} not found");

        if (quotation.Status != QuotationStatus.Pending && quotation.Status != QuotationStatus.Draft)
            throw new InvalidOperationException("Only draft or pending quotations can be approved");

        quotation.Status = QuotationStatus.Approved;
        quotation.ApprovedByUserId = userId;
        quotation.ApprovedDate = DateTime.UtcNow;
        quotation.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);
        return MapToDto(quotation);
    }

    public async Task<SalesOrderDto?> ConvertToSalesOrderAsync(int id, Guid userId, CancellationToken cancellationToken = default)
    {
        var quotation = await _context.Quotations
            .Include(q => q.Lines)
            .FirstOrDefaultAsync(q => q.Id == id, cancellationToken);

        if (quotation == null)
            throw new InvalidOperationException($"Quotation with ID {id} not found");

        return await ConvertToSalesOrderAsync(quotation, userId, cancellationToken);
    }

    /// <summary>
    /// The SAP view of the quotations page lists SAP documents, whose only key is the DocEntry, so
    /// its convert button has to be resolved to the local quotation that was posted as that
    /// DocEntry. The two keys must never be tried against each other: a local Id that happens to
    /// equal another quotation's DocEntry would convert the wrong quotation.
    /// </summary>
    public async Task<SalesOrderDto?> ConvertSapQuotationToSalesOrderAsync(int sapDocEntry, Guid userId, CancellationToken cancellationToken = default)
    {
        var quotation = await _context.Quotations
            .Include(q => q.Lines)
            .FirstOrDefaultAsync(q => q.SAPDocEntry == sapDocEntry, cancellationToken);

        if (quotation == null)
            throw new InvalidOperationException(
                "This quotation was created directly in SAP, so ShopInventory has no copy of it to convert. " +
                "Copy it to a sales order in SAP instead.");

        return await ConvertToSalesOrderAsync(quotation, userId, cancellationToken);
    }

    private async Task<SalesOrderDto?> ConvertToSalesOrderAsync(QuotationEntity quotation, Guid userId, CancellationToken cancellationToken)
    {
        // SAP keeps the quotation open after a ShopInventory conversion, so the SAP view still offers
        // the button; say what happened rather than that the status is wrong.
        if (quotation.Status == QuotationStatus.Converted)
            throw new InvalidOperationException(
                $"Quotation {quotation.QuotationNumber} has already been converted to a sales order.");

        if (quotation.Status != QuotationStatus.Approved && quotation.Status != QuotationStatus.Accepted)
            throw new InvalidOperationException("Only approved or accepted quotations can be converted to sales orders");

        if (quotation.ValidUntil.HasValue && quotation.ValidUntil.Value < DateTime.UtcNow)
            throw new InvalidOperationException("This quotation has expired and cannot be converted");

        var sapBaseLines = await ResolveSapBaseLinesAsync(quotation, cancellationToken);

        // Generate sales order number
        var today = DateTime.UtcNow.ToString("yyyyMMdd");
        var prefix = $"SO-{today}-";
        var lastOrder = await _context.SalesOrders
            .Where(o => o.OrderNumber.StartsWith(prefix))
            .OrderByDescending(o => o.OrderNumber)
            .FirstOrDefaultAsync(cancellationToken);

        var sequence = 1;
        if (lastOrder != null)
        {
            var lastSequence = lastOrder.OrderNumber.Replace(prefix, "");
            if (int.TryParse(lastSequence, out int parsed))
                sequence = parsed + 1;
        }

        var orderNumber = $"{prefix}{sequence:D4}";

        var salesOrder = new SalesOrderEntity
        {
            OrderNumber = orderNumber,
            OrderDate = DateTime.UtcNow,
            DeliveryDate = quotation.ValidUntil,
            CardCode = quotation.CardCode,
            CardName = quotation.CardName,
            CustomerRefNo = quotation.CustomerRefNo,
            Comments = $"Created from Quotation {quotation.QuotationNumber}",
            SalesPersonCode = quotation.SalesPersonCode,
            SalesPersonName = quotation.SalesPersonName,
            Currency = quotation.Currency,
            ExchangeRate = quotation.ExchangeRate,
            DiscountPercent = quotation.DiscountPercent,
            ShipToAddress = quotation.ShipToAddress,
            BillToAddress = quotation.BillToAddress,
            WarehouseCode = quotation.WarehouseCode,
            CreatedByUserId = userId,
            Status = SalesOrderStatus.Draft,
            SubTotal = quotation.SubTotal,
            TaxAmount = quotation.TaxAmount,
            DiscountAmount = quotation.DiscountAmount,
            DocTotal = quotation.DocTotal
        };

        foreach (var line in quotation.Lines)
        {
            var isBased = sapBaseLines.Contains(line.LineNum);
            salesOrder.Lines.Add(new SalesOrderLineEntity
            {
                BaseType = isBased ? SalesOrderLineEntity.SapQuotationObjectType : null,
                BaseEntry = isBased ? quotation.SAPDocEntry : null,
                BaseLine = isBased ? line.LineNum : null,
                LineNum = line.LineNum,
                ItemCode = line.ItemCode,
                ItemDescription = line.ItemDescription,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                DiscountPercent = line.DiscountPercent,
                TaxPercent = line.TaxPercent,
                LineTotal = line.LineTotal,
                WarehouseCode = line.WarehouseCode,
                UoMCode = line.UoMCode
            });
        }

        _context.SalesOrders.Add(salesOrder);

        // Link through the navigation, not SalesOrderId: before the save the order's Id is still 0,
        // and writing that as the foreign key failed the constraint, so no conversion ever saved.
        // EF orders the inserts and fills in the generated Id in the one save.
        quotation.Status = QuotationStatus.Converted;
        quotation.SalesOrder = salesOrder;
        quotation.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Converted quotation {QuotationNumber} to sales order {OrderNumber}", quotation.QuotationNumber, orderNumber);

        return new SalesOrderDto
        {
            Id = salesOrder.Id,
            OrderNumber = salesOrder.OrderNumber,
            OrderDate = salesOrder.OrderDate,
            DeliveryDate = salesOrder.DeliveryDate,
            CardCode = salesOrder.CardCode,
            CardName = salesOrder.CardName,
            Status = salesOrder.Status,
            Currency = salesOrder.Currency,
            SubTotal = salesOrder.SubTotal,
            TaxAmount = salesOrder.TaxAmount,
            DiscountPercent = salesOrder.DiscountPercent,
            DiscountAmount = salesOrder.DiscountAmount,
            DocTotal = salesOrder.DocTotal
        };
    }

    /// <summary>
    /// The quotation lines the sales order can be based on in SAP, by LineNum. A based line is what
    /// lets SAP draw the quotation down and close it; without it SAP keeps the quotation open after
    /// the order is posted, and the SAP view keeps offering to convert it again.
    /// </summary>
    /// <remarks>
    /// A line is based only when SAP still has the same item on that LineNum with at least the
    /// quantity being ordered: a repriced quotation can differ from SAP's copy, and SAP refuses a based
    /// line that does not match its base. Such a line is posted unbased rather than failing the order.
    /// A quotation SAP has closed or cancelled is refused, since closed usually means it was already
    /// ordered there.
    /// </remarks>
    private async Task<HashSet<int>> ResolveSapBaseLinesAsync(QuotationEntity quotation, CancellationToken cancellationToken)
    {
        var based = new HashSet<int>();
        if (quotation.SAPDocEntry is not { } docEntry)
            return based;

        SAPQuotation? sapQuotation;
        try
        {
            sapQuotation = await _sapClient.GetQuotationByDocEntryAsync(docEntry, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not read SAP quotation DocEntry {DocEntry} for {QuotationNumber}; the sales order will not be linked to it and SAP will keep the quotation open",
                docEntry, quotation.QuotationNumber);
            return based;
        }

        if (sapQuotation == null)
        {
            _logger.LogWarning(
                "SAP quotation DocEntry {DocEntry} for {QuotationNumber} was not found; the sales order will not be linked to it",
                docEntry, quotation.QuotationNumber);
            return based;
        }

        if (string.Equals(sapQuotation.Cancelled, "tYES", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Quotation {quotation.QuotationNumber} has been cancelled in SAP (DocNum {sapQuotation.DocNum}), so it cannot be converted.");

        if (string.Equals(sapQuotation.DocumentStatus, "bost_Close", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Quotation {quotation.QuotationNumber} is closed in SAP (DocNum {sapQuotation.DocNum}), which usually means it has already been ordered there.");

        if (!string.Equals(sapQuotation.CardCode?.Trim(), quotation.CardCode.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "SAP quotation DocEntry {DocEntry} is for {SapCardCode}, not {CardCode}; the sales order for {QuotationNumber} will not be linked to it",
                docEntry, sapQuotation.CardCode, quotation.CardCode, quotation.QuotationNumber);
            return based;
        }

        var sapLines = (sapQuotation.DocumentLines ?? [])
            .GroupBy(line => line.LineNum)
            .ToDictionary(group => group.Key, group => group.First());

        foreach (var line in quotation.Lines)
        {
            if (sapLines.TryGetValue(line.LineNum, out var sapLine)
                && string.Equals(sapLine.ItemCode?.Trim(), line.ItemCode.Trim(), StringComparison.OrdinalIgnoreCase)
                && line.Quantity <= (sapLine.Quantity ?? 0))
            {
                based.Add(line.LineNum);
            }
            else
            {
                _logger.LogWarning(
                    "Quotation {QuotationNumber} line {LineNum} ({ItemCode} x {Quantity}) does not match SAP quotation DocEntry {DocEntry}; it will be ordered without a link to the quotation",
                    quotation.QuotationNumber, line.LineNum, line.ItemCode, line.Quantity, docEntry);
            }
        }

        return based;
    }

    public async Task<string> GenerateQuotationNumberAsync(CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.ToString("yyyyMMdd");
        var prefix = $"QT-{today}-";

        var lastQuotation = await _context.Quotations
            .Where(q => q.QuotationNumber.StartsWith(prefix))
            .OrderByDescending(q => q.QuotationNumber.Length)
            .ThenByDescending(q => q.QuotationNumber)
            .FirstOrDefaultAsync(cancellationToken);

        var sequence = 1L;
        if (lastQuotation != null)
        {
            var lastSequence = lastQuotation.QuotationNumber.Replace(prefix, "");
            if (long.TryParse(lastSequence, out var parsed))
                sequence = parsed + 1;
        }

        return $"{prefix}{sequence:D4}";
    }

    private static bool IsDuplicateQuotationNumber(DbUpdateException exception)
        => exception.InnerException is PostgresException postgresException
           && postgresException.SqlState == PostgresErrorCodes.UniqueViolation
           && postgresException.ConstraintName?.Contains("QuotationNumber", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsDuplicateClientRequestId(DbUpdateException exception)
        => exception.InnerException is PostgresException postgresException
           && postgresException.SqlState == PostgresErrorCodes.UniqueViolation
           && postgresException.ConstraintName?.Contains("ClientRequestId", StringComparison.OrdinalIgnoreCase) == true;

    private static string? NormalizeClientRequestId(string? clientRequestId)
        => string.IsNullOrWhiteSpace(clientRequestId) ? null : clientRequestId.Trim();

    private static string NormalizeQuotationOrigin(string? source)
        => string.IsNullOrWhiteSpace(source) ? DefaultQuotationOrigin : source.Trim();

    private static string ResolveUserDisplayName(string? firstName, string? lastName, string? username)
    {
        var fullName = $"{firstName} {lastName}".Trim();
        if (!string.IsNullOrWhiteSpace(fullName))
            return fullName;

        return !string.IsNullOrWhiteSpace(username) ? username : "Unknown";
    }

    private static (string Comments, bool Trimmed) AppendCommentWithinLimit(string? existingComments, string newComment)
    {
        if (newComment.Length >= MaxCommentsLength)
            return (newComment[^MaxCommentsLength..], true);

        if (string.IsNullOrWhiteSpace(existingComments))
            return (newComment, false);

        const string separator = "\n";
        var combined = $"{existingComments}{separator}{newComment}";
        if (combined.Length <= MaxCommentsLength)
            return (combined, false);

        const string ellipsis = "...";
        var availableExistingLength = MaxCommentsLength - newComment.Length - separator.Length;
        if (availableExistingLength <= ellipsis.Length)
            return (newComment, true);

        var retainedExistingLength = availableExistingLength - ellipsis.Length;
        var retainedExisting = existingComments.Length > retainedExistingLength
            ? $"{ellipsis}{existingComments[^retainedExistingLength..]}"
            : existingComments;

        return ($"{retainedExisting}{separator}{newComment}", true);
    }

    private async Task ValidateAndNormalizeQuotationRequestAsync(CreateQuotationRequest request, CancellationToken cancellationToken)
    {
        var validationErrors = RecursiveDataAnnotationsValidator.Validate(request);

        request.ClientRequestId = NormalizeClientRequestId(request.ClientRequestId);
        request.Source = NormalizeQuotationOrigin(request.Source);

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            validationErrors.Add("Currency is required");
        }
        else
        {
            request.Currency = request.Currency.Trim().ToUpperInvariant();
        }

        validationErrors.AddRange(await UomQuantityValidation.ValidateAndNormalizeLineQuantitiesAsync(
            _context,
            request.Lines,
            line => line.ItemCode,
            line => line.Quantity,
            line => line.UoMCode,
            (line, uomCode) => line.UoMCode = uomCode,
            cancellationToken,
            requireAtLeastOneLine: false));

        if (validationErrors.Count == 0)
            return;

        throw new InvalidOperationException($"Quotation validation failed: {string.Join("; ", validationErrors)}");
    }

    #region Mapping Methods

    private static QuotationDto MapToDto(QuotationEntity entity)
    {
        return new QuotationDto
        {
            Id = entity.Id,
            SAPDocEntry = entity.SAPDocEntry,
            SAPDocNum = entity.SAPDocNum,
            QuotationNumber = entity.QuotationNumber,
            QuotationDate = entity.QuotationDate,
            ValidUntil = entity.ValidUntil,
            CardCode = entity.CardCode,
            CardName = entity.CardName,
            CustomerRefNo = entity.CustomerRefNo,
            ContactPerson = entity.ContactPerson,
            Status = entity.Status,
            Comments = entity.Comments,
            TermsAndConditions = entity.TermsAndConditions,
            SalesPersonCode = entity.SalesPersonCode,
            SalesPersonName = entity.SalesPersonName,
            Currency = entity.Currency,
            ExchangeRate = entity.ExchangeRate,
            SubTotal = entity.SubTotal,
            TaxAmount = entity.TaxAmount,
            DiscountPercent = entity.DiscountPercent,
            DiscountAmount = entity.DiscountAmount,
            DocTotal = entity.DocTotal,
            ShipToAddress = entity.ShipToAddress,
            BillToAddress = entity.BillToAddress,
            WarehouseCode = entity.WarehouseCode,
            ClientRequestId = entity.ClientRequestId,
            CreatedByUserId = entity.CreatedByUserId,
            CreatedByUserName = entity.CreatedByUser?.Username,
            ApprovedByUserId = entity.ApprovedByUserId,
            ApprovedByUserName = entity.ApprovedByUser?.Username,
            ApprovedDate = entity.ApprovedDate,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt,
            SalesOrderId = entity.SalesOrderId,
            IsSynced = entity.IsSynced,
            Lines = entity.Lines.Select(l => new QuotationLineDto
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
                UoMCode = l.UoMCode
            }).ToList()
        };
    }

    #endregion
}
