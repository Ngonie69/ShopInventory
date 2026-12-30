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

    /// <summary>A day, without its year while that is this one.</summary>
    public static string ShortDate(DateTime date) => date.ToString(
        date.Year == IAuditService.ToCAT(DateTime.UtcNow).Year ? "dd MMM" : "dd MMM yyyy", CultureInfo.InvariantCulture);

    public static string Crates(decimal quantity) =>
        quantity == 1 ? "1 crate" : $"{quantity.ToString("#,0.##", CultureInfo.InvariantCulture)} crates";
}
