// Mirrors ShopInventory/Features/VanSalesReports/Queries/GetVanMonthTargets/GetVanMonthTargetsQuery.cs.

namespace ShopInventory.Web.Models;

/// <summary>One month's sales targets, a row per truck.</summary>
public class VanMonthTargets
{
    /// <summary>The first of the month.</summary>
    public DateTime Month { get; set; }

    /// <summary>Monday to Friday in the month.</summary>
    public int WorkingDays { get; set; }

    public List<VanRouteMonthTarget> Routes { get; set; } = [];

    /// <summary>What the live trucks owe this month between them, VAT included.</summary>
    public decimal? Total { get; set; }
}

/// <summary>One truck's target for a month.</summary>
public class VanRouteMonthTarget
{
    public int RouteId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Territory { get; set; }
    public bool IsLive { get; set; }

    /// <summary>The month's own target, VAT included; null when none was set.</summary>
    public decimal? MonthTarget { get; set; }

    /// <summary>The route's daily target, which stands in for a month without its own.</summary>
    public decimal? DailySalesTarget { get; set; }

    /// <summary>The daily target times the month's working days.</summary>
    public decimal? FromDailyTarget { get; set; }

    public string? UpdatedByName { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    /// <summary>What the reports hold the truck to for the month.</summary>
    public decimal? EffectiveTarget { get; set; }
}

/// <summary>One truck's target as the page sends it; null or zero clears the month's own target.</summary>
public sealed record VanRouteMonthTargetInput(int RouteId, decimal? SalesTarget);
