using System.Globalization;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>What a POD's row says in the little room a phone gives it, the same on all three POD tabs.</summary>
internal static class PodRowText
{
    /// <summary>The two to four letters on the tile that stands for the file.</summary>
    public static string FileKind(string fileName, string? mimeType)
    {
        if (mimeType == "application/pdf") return "PDF";
        if (mimeType == "image/jpeg") return "JPG";

        var extension = Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant();
        return extension.Length is > 0 and < 5 ? extension : "FILE";
    }

    /// <summary>When a POD was uploaded, short enough to stand beside the customer's name.</summary>
    public static string ShortWhen(DateTime uploadedAtUtc)
    {
        var uploaded = IAuditService.ToCAT(uploadedAtUtc);
        return uploaded.Date == IAuditService.ToCAT(DateTime.UtcNow).Date
            ? $"Today {uploaded:HH:mm}"
            : ShortDate(uploaded);
    }

    /// <summary>The day and the time, where there is room for both.</summary>
    public static string When(DateTime uploadedAtUtc)
    {
        var uploaded = IAuditService.ToCAT(uploadedAtUtc);
        return $"{ShortDate(uploaded)}, {uploaded:HH:mm}";
    }

    /// <summary>A day, without its year while that is this one.</summary>
    public static string ShortDate(DateTime date) => date.ToString(
        date.Year == IAuditService.ToCAT(DateTime.UtcNow).Year ? "dd MMM" : "dd MMM yyyy", CultureInfo.InvariantCulture);

    public static string Crates(decimal quantity) => quantity == 1 ? "1 crate" : $"{Number(quantity)} crates";

    public static string Number(decimal quantity) => quantity.ToString("#,0.##", CultureInfo.InvariantCulture);

    /// <summary>The same number without the noughts it was stored with, which a box to type in would show.</summary>
    public static decimal Plain(decimal quantity) => quantity / 1.0000000000000000000000000000m;
}
