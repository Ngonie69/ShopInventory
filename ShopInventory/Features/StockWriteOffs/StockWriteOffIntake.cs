using ErrorOr;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Validation;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.StockWriteOffs;

/// <summary>
/// What a write-off goes through before it is a record, whichever way it came in: the Web's one-step
/// count-and-post, or a till reporting wastage for the office.
/// </summary>
/// <remarks>
/// Shared so that a till request is held to exactly the reasons, units and idempotency a Web count is.
/// None of it needs SAP to be answering: the reason list falls back to the configured one, and the unit
/// normalisation reads the local item cache.
/// </remarks>
public static class StockWriteOffIntake
{
    /// <summary>
    /// The reason must be one SAP will accept where SAP defines the list, because SAP rejects a value
    /// its own field does not carry and the refusal arrives only when the document is posted.
    /// </summary>
    public static async Task<ErrorOr<Success>> CheckReasonAsync(
        ISAPServiceLayerClient sapClient,
        StockWriteOffSettings settings,
        ILogger logger,
        string reason,
        CancellationToken cancellationToken)
    {
        var trimmed = reason.Trim();

        IReadOnlyList<SapDocumentLineReason> sapReasons;
        try
        {
            sapReasons = await sapClient.GetGoodsIssueLineReasonsAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            // SAP not answering must not stop a write-off being recorded against the configured list.
            logger.LogWarning(exception, "Could not read the goods issue reasons from SAP; using the configured list");
            sapReasons = Array.Empty<SapDocumentLineReason>();
        }

        var allowed = sapReasons.Count > 0
            ? sapReasons.Select(row => row.Value).ToList()
            : settings.Reasons;

        // Nothing offering a list is not the same as offering an empty one. SAP defines no reason
        // field on this company database and the settings name no reasons either, so there is no
        // list for the reason to be wrong against — refusing every write-off over a missing setting
        // would be worse than recording the words the operator typed.
        if (allowed.Count == 0)
        {
            return Result.Success;
        }

        return allowed.Any(value => string.Equals(value, trimmed, StringComparison.OrdinalIgnoreCase))
            ? Result.Success
            : Errors.StockWriteOff.UnknownReason(trimmed);
    }

    /// <summary>
    /// Quantities and units settled before anything is persisted, so a record is never written for a
    /// document that could never have been built. Fills in each line's unit where it named none.
    /// </summary>
    public static async Task<ErrorOr<Success>> NormalizeLinesAsync(
        ApplicationDbContext context,
        List<CreateStockWriteOffLineDto> lines,
        CancellationToken cancellationToken)
    {
        var quantityErrors = await UomQuantityValidation.ValidateAndNormalizeLineQuantitiesAsync(
            context,
            lines,
            line => line.ItemCode,
            line => line.Quantity,
            line => line.UoMCode,
            (line, uomCode) => line.UoMCode = uomCode,
            cancellationToken);

        return quantityErrors.Count > 0
            ? Errors.StockWriteOff.LinesInvalid(string.Join("; ", quantityErrors))
            : Result.Success;
    }

    /// <summary>
    /// Finds the write-off this request already raised, or raises it.
    /// </summary>
    /// <remarks>
    /// The unique index on <see cref="StockWriteOffEntity.ClientRequestId"/> is the real guard: two
    /// submits racing each other both miss the read, and the loser's insert is what tells it so. Found
    /// is returned as it stands, whatever its status — the caller decides what that means.
    /// </remarks>
    public static async Task<ErrorOr<(StockWriteOffEntity WriteOff, bool Existed)>> FindOrCreateAsync(
        ApplicationDbContext context,
        StockWriteOffDraft draft,
        CancellationToken cancellationToken)
    {
        var clientRequestId = string.IsNullOrWhiteSpace(draft.ClientRequestId)
            ? Guid.NewGuid().ToString("N")
            : draft.ClientRequestId.Trim();

        var existing = await context.StockWriteOffs
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.ClientRequestId == clientRequestId, cancellationToken);

        if (existing is not null)
        {
            return existing.RaisedByUserId == draft.UserId
                ? (existing, true)
                : Errors.StockWriteOff.DuplicateRequestFromAnotherUser;
        }

        var writeOff = new StockWriteOffEntity
        {
            ClientRequestId = clientRequestId,
            RaisedByUserId = draft.UserId,
            RaisedByName = draft.UserName,
            WarehouseCode = draft.WarehouseCode,
            Reason = draft.Reason.Trim(),
            Remarks = string.IsNullOrWhiteSpace(draft.Remarks) ? null : draft.Remarks.Trim(),
            DocDate = draft.DocDate,
            Source = draft.Source,
            CreatedAtUtc = DateTime.UtcNow,
            Status = draft.Status,
            Lines = draft.Lines
                .Select((line, index) => new StockWriteOffLineEntity
                {
                    LineNum = index + 1,
                    ItemCode = UomQuantityValidation.NormalizeItemCode(line.ItemCode) ?? line.ItemCode.Trim(),
                    ItemDescription = line.ItemDescription,
                    Quantity = line.Quantity,
                    UoMCode = line.UoMCode,
                    BatchNumber = string.IsNullOrWhiteSpace(line.BatchNumber) ? null : line.BatchNumber.Trim(),
                    SerialNumber = string.IsNullOrWhiteSpace(line.SerialNumber) ? null : line.SerialNumber.Trim()
                })
                .ToList()
        };

        context.StockWriteOffs.Add(writeOff);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Lost the race on the unique index. The winner's row is the write-off this request
            // raised, so adopt it rather than reporting a failure the caller cannot act on.
            context.Entry(writeOff).State = EntityState.Detached;
            foreach (var line in writeOff.Lines)
                context.Entry(line).State = EntityState.Detached;

            var winner = await context.StockWriteOffs
                .AsNoTracking()
                .FirstOrDefaultAsync(row => row.ClientRequestId == clientRequestId, cancellationToken);

            if (winner is null)
                throw;

            return winner.RaisedByUserId == draft.UserId
                ? (winner, true)
                : Errors.StockWriteOff.DuplicateRequestFromAnotherUser;
        }

        return (writeOff, false);
    }

    /// <summary>Reads one write-off as the API returns it.</summary>
    public static Task<StockWriteOffDetailDto?> ReadDetailAsync(
        ApplicationDbContext context,
        int writeOffId,
        CancellationToken cancellationToken)
    {
        return context.StockWriteOffs
            .AsNoTracking()
            .Where(row => row.Id == writeOffId)
            .Select(StockWriteOffProjections.Detail)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>A <c>yyyy-MM-dd</c> date, or null when the text is empty or is not one.</summary>
    public static DateOnly? ParseIsoDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return DateOnly.TryParseExact(
            value.Trim(),
            "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out var parsed)
            ? parsed
            : null;
    }

    /// <summary>SAP's business day: today in Harare, which is what SAP posts on when no date is named.</summary>
    public static DateOnly BusinessToday() => DateOnly.FromDateTime(AuditService.ToCAT(DateTime.UtcNow));
}

/// <summary>A write-off about to be recorded: who, where, why, when, and what.</summary>
public sealed record StockWriteOffDraft(
    string? ClientRequestId,
    Guid UserId,
    string UserName,
    string WarehouseCode,
    string Reason,
    string? Remarks,
    DateOnly? DocDate,
    string Source,
    string Status,
    IReadOnlyList<CreateStockWriteOffLineDto> Lines);
