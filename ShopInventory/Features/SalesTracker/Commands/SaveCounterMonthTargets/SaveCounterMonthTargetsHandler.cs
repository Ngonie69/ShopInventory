using System.Globalization;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.SalesTracker.Queries.GetCounterMonthTargets;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.SalesTracker.Commands.SaveCounterMonthTargets;

public sealed class SaveCounterMonthTargetsHandler(
    ApplicationDbContext db,
    IAuditService auditService,
    IOptions<TaxSettings> tax,
    ILogger<SaveCounterMonthTargetsHandler> logger)
    : IRequestHandler<SaveCounterMonthTargetsCommand, ErrorOr<CounterMonthTargets>>
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    public async Task<ErrorOr<CounterMonthTargets>> Handle(SaveCounterMonthTargetsCommand command, CancellationToken cancellationToken)
    {
        var month = SalesTrackerCalendar.MonthOf(command.Month);
        if (month < GetSalesTrackerHandler.EarliestDay || month > GetSalesTrackerHandler.LatestDay)
        {
            return Errors.SalesTracker.DayOutOfRange;
        }

        var daysInMonth = SalesTrackerCalendar.DaysIn(month);
        var vatRate = tax.Value.VatRate;
        var wanted = new List<CounterMonthTargetEntity>();
        var position = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var input in command.Targets)
        {
            var business = input.Business?.Trim().ToLowerInvariant() ?? string.Empty;
            if (business is not (SaleBusinesses.Shops or SaleBusinesses.Vending))
            {
                return Errors.SalesTracker.UnknownBusiness(input.Business ?? string.Empty);
            }

            var code = input.Code?.Trim().ToUpperInvariant() ?? string.Empty;
            if (code.Length == 0)
            {
                return Errors.SalesTracker.OutletRequired;
            }

            var label = input.Label?.Trim() ?? string.Empty;
            if (label.Length == 0)
            {
                return Errors.SalesTracker.LabelRequired;
            }

            if (wanted.Any(target => target.Business == business && target.OutletCode == code))
            {
                return Errors.SalesTracker.OutletRepeated(code);
            }

            if (input.TargetInclVat <= 0)
            {
                return Errors.SalesTracker.TargetNotPositive(label);
            }

            if (input.TargetInclVat > Errors.SalesTracker.MaximumMonthTarget)
            {
                return Errors.SalesTracker.TargetTooLarge(label);
            }

            if (input.TargetExclVat is < 0)
            {
                return Errors.SalesTracker.TargetNegative(label);
            }

            // Cents only. The figure before VAT is management's own where given: theirs is worked from the
            // grand total's shares, and can be a cent off the one with VAT divided back.
            var inclVat = decimal.Round(input.TargetInclVat, 2);
            var exclVat = decimal.Round(input.TargetExclVat ?? inclVat / (1m + vatRate), 2);
            if (exclVat > inclVat)
            {
                return Errors.SalesTracker.BeforeVatAboveWithVat(label);
            }

            var days = input.TargetDays ?? daysInMonth;
            if (days < 1 || days > daysInMonth)
            {
                return Errors.SalesTracker.TargetDaysOutOfRange(label, daysInMonth);
            }

            // A vendor count is a vending centre's alone.
            var vendors = business == SaleBusinesses.Vending ? input.Vendors : null;
            if (vendors is < 1 or > Errors.SalesTracker.MaximumVendors)
            {
                return Errors.SalesTracker.VendorsOutOfRange(label);
            }

            var order = input.SortOrder ?? position.GetValueOrDefault(business) + 1;
            position[business] = Math.Max(position.GetValueOrDefault(business), order);

            wanted.Add(new CounterMonthTargetEntity
            {
                Month = month,
                Business = business,
                OutletCode = code,
                Label = label.Length > 100 ? label[..100] : label,
                TargetExclVat = exclVat,
                TargetInclVat = inclVat,
                TargetDays = days,
                SortOrder = order,
                Vendors = vendors
            });
        }

        List<ProductLineMonthTargetEntity>? wantedUnits = null;
        if (command.ProductLineUnits is { } askedUnits)
        {
            wantedUnits = [];
            foreach (var input in askedUnits)
            {
                var outlet = input.OutletCode?.Trim().ToUpperInvariant() ?? string.Empty;
                var item = input.ItemCode?.Trim().ToUpperInvariant() ?? string.Empty;
                if (outlet.Length == 0 || item.Length == 0)
                {
                    return Errors.SalesTracker.OutletRequired;
                }

                if (input.Units <= 0m || input.Units > Errors.SalesTracker.MaximumMonthUnits)
                {
                    return Errors.SalesTracker.UnitsTargetOutOfRange;
                }

                if (wantedUnits.Any(target => target.OutletCode == outlet && target.ItemCode == item))
                {
                    return Errors.SalesTracker.OutletRepeated($"{outlet} {item}");
                }

                wantedUnits.Add(new ProductLineMonthTargetEntity
                {
                    Month = month, OutletCode = outlet, ItemCode = item, Units = decimal.Round(input.Units, 2)
                });
            }
        }

        var existing = await db.CounterMonthTargets
            .AsTracking()
            .Where(target => target.Month == month)
            .ToListAsync(cancellationToken);

        var actor = command.ActingUserId is { } actorId
            ? await db.Users.AsNoTracking().Where(user => user.Id == actorId).Select(user => user.Username).FirstOrDefaultAsync(cancellationToken)
            : null;

        var now = DateTime.UtcNow;
        var changes = new List<string>();

        foreach (var row in existing.Where(row => !wanted.Any(target => target.Business == row.Business && target.OutletCode == row.OutletCode)))
        {
            db.CounterMonthTargets.Remove(row);
            changes.Add($"{row.Label} cleared (was {Money(row.TargetInclVat)})");
        }

        foreach (var target in wanted)
        {
            var row = existing.FirstOrDefault(candidate => candidate.Business == target.Business && candidate.OutletCode == target.OutletCode);
            if (row is null)
            {
                target.UpdatedByUserId = command.ActingUserId;
                target.UpdatedByName = actor;
                target.CreatedAt = now;
                db.CounterMonthTargets.Add(target);
                changes.Add($"{target.Label} set to {Money(target.TargetInclVat)} over {target.TargetDays} days");
                continue;
            }

            var changed = row.Label != target.Label
                || row.TargetExclVat != target.TargetExclVat
                || row.TargetInclVat != target.TargetInclVat
                || row.TargetDays != target.TargetDays
                || row.SortOrder != target.SortOrder
                || row.Vendors != target.Vendors;
            if (!changed)
            {
                continue;
            }

            if (row.TargetInclVat != target.TargetInclVat || row.TargetDays != target.TargetDays)
            {
                changes.Add($"{target.Label} {Money(row.TargetInclVat)} over {row.TargetDays} days → {Money(target.TargetInclVat)} over {target.TargetDays} days");
            }
            else
            {
                changes.Add($"{target.Label} details changed");
            }

            row.Label = target.Label;
            row.TargetExclVat = target.TargetExclVat;
            row.TargetInclVat = target.TargetInclVat;
            row.TargetDays = target.TargetDays;
            row.SortOrder = target.SortOrder;
            row.Vendors = target.Vendors;
            row.UpdatedByUserId = command.ActingUserId;
            row.UpdatedByName = actor;
            row.UpdatedAt = now;
        }

        if (wantedUnits is not null)
        {
            var savedUnits = await db.ProductLineMonthTargets
                .AsTracking()
                .Where(target => target.Month == month)
                .ToListAsync(cancellationToken);

            var unitChanges = 0;
            foreach (var row in savedUnits.Where(row => !wantedUnits.Any(target => target.OutletCode == row.OutletCode && target.ItemCode == row.ItemCode)))
            {
                db.ProductLineMonthTargets.Remove(row);
                unitChanges++;
            }

            foreach (var target in wantedUnits)
            {
                var row = savedUnits.FirstOrDefault(candidate => candidate.OutletCode == target.OutletCode && candidate.ItemCode == target.ItemCode);
                if (row is null)
                {
                    target.UpdatedByUserId = command.ActingUserId;
                    target.UpdatedByName = actor;
                    target.CreatedAt = now;
                    db.ProductLineMonthTargets.Add(target);
                    unitChanges++;
                }
                else if (row.Units != target.Units)
                {
                    row.Units = target.Units;
                    row.UpdatedByUserId = command.ActingUserId;
                    row.UpdatedByName = actor;
                    row.UpdatedAt = now;
                    unitChanges++;
                }
            }

            if (unitChanges > 0)
            {
                changes.Add($"{GetSalesTrackerHandler.ProductLinesGroupName} units targets: {unitChanges} changed, "
                    + $"{Units(wantedUnits.Sum(target => target.Units))} in all");
            }
        }

        if (changes.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);

            logger.LogInformation(
                "Shop and vending targets for {Month:yyyy-MM} saved by {Actor}: {Changes}",
                month, actor ?? "unknown", string.Join("; ", changes));

            try
            {
                await auditService.LogAsync(
                    AuditActions.SaveCounterMonthTargets,
                    "CounterMonthTarget",
                    month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    $"Shop and vending targets for {month.ToString("MMMM yyyy", Us)}: {string.Join("; ", changes)}.",
                    true);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The shop and vending target change for {Month:yyyy-MM} could not be written to the audit log", month);
            }
        }

        return await GetCounterMonthTargetsHandler.LoadAsync(db, month, vatRate, cancellationToken);
    }

    private static string Money(decimal amount) => amount.ToString("$#,##0.00", Us);

    private static string Units(decimal units) => $"{units.ToString("#,##0.##", Us)} units";
}
