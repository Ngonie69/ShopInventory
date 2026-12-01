using System.Globalization;
using ShopInventory.Web.Features.ReportProductGroups;
using ShopInventory.Web.Features.Reports.MonthOnMonth;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>
/// What the management report is built from besides the truck report, worked out the same way for the page
/// and for the scheduled email, so the two cannot count a different product group or name a truck differently.
/// </summary>
public static class VanManagementReportInputs
{
    /// <summary>
    /// The group the report counts when nobody has chosen one: the one a link named, else the workbook's own
    /// 5 litre Shamiso columns, else the first.
    /// </summary>
    public static ReportProductGroupDto? DefaultGroup(IReadOnlyList<ReportProductGroupDto> groups, int? namedId = null) =>
        (namedId is { } id ? groups.FirstOrDefault(group => group.Id == id) : null)
        ?? groups.FirstOrDefault(group => group.Name.Contains("shamiso", StringComparison.OrdinalIgnoreCase))
        ?? groups.FirstOrDefault(group => group.Name.Contains("5l", StringComparison.OrdinalIgnoreCase)
                                          || group.Name.Contains("5 l", StringComparison.OrdinalIgnoreCase))
        ?? groups.FirstOrDefault();

    /// <summary>Whether any of these groups names an SAP item group, which only the item master can expand.</summary>
    public static bool NeedsItemMaster(IEnumerable<ReportProductGroupDto> groups) =>
        groups.Any(group => group.Members.Any(member => member.Kind == ReportProductGroupMemberKind.ItemGroup));

    /// <summary>A group's items: those it names, and every item in an SAP item group it names.</summary>
    public static IReadOnlyCollection<string> ItemCodesOf(ReportProductGroupDto? group, MonthOnMonthItemMaster? itemMaster)
    {
        if (group is null)
        {
            return [];
        }

        var codes = group.Members
            .Where(member => member.Kind == ReportProductGroupMemberKind.Item)
            .Select(member => member.Code.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);

        var itemGroups = group.Members
            .Where(member => member.Kind == ReportProductGroupMemberKind.ItemGroup)
            .Select(member => int.TryParse(member.Code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : (int?)null)
            .Where(number => number.HasValue)
            .Select(number => number!.Value)
            .ToHashSet();

        if (itemGroups.Count > 0 && itemMaster is not null)
        {
            foreach (var (code, info) in itemMaster.Items)
            {
                if (info.ItemsGroupCode is { } itemGroup && itemGroups.Contains(itemGroup))
                {
                    codes.Add(code.Trim().ToUpperInvariant());
                }
            }
        }

        return codes;
    }

    /// <summary>SAP business partner names by code, inactive partners too, so a closed van account keeps its name.</summary>
    public static Dictionary<string, string> PartnerNames(IEnumerable<BusinessPartnerDto> partners) =>
        partners
            .Where(partner => !string.IsNullOrWhiteSpace(partner.CardCode) && !string.IsNullOrWhiteSpace(partner.CardName))
            .GroupBy(partner => partner.CardCode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().CardName!.Trim(), StringComparer.OrdinalIgnoreCase);
}
