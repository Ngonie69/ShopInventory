namespace ShopInventory.Web.Services;

/// <summary>
/// When two audit rows are one action recorded twice: the same user, role, action, subject and
/// outcome, no more than five seconds apart.
/// </summary>
/// <remarks>
/// This app and the API each keep an audit log, and some actions are written to both. The API carries
/// the same rule under the same name (ShopInventory.Features.UserActivity) and is sent the keys worked
/// out here for this app's rows, so the two must give the same key for the same row.
/// <c>AuditDuplicateRuleTests</c> fails when they stop doing so.
/// </remarks>
public static class AuditDuplicateRule
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    private const ulong OffsetBasis = 14695981039346656037;
    private const ulong Prime = 1099511628211;

    /// <summary>
    /// What makes a row the same action as another, as a 64-bit FNV-1a hash. Only letters and digits
    /// count, in upper case. The details count only for a row that names no entity, and the error only
    /// for one that failed.
    /// </summary>
    public static long KeyOf(
        string? username,
        string? userRole,
        string? action,
        string? entityType,
        string? entityId,
        string? details,
        string? errorMessage,
        bool isSuccess)
    {
        var hash = OffsetBasis;
        AddPart(ref hash, username);
        AddPart(ref hash, userRole);
        AddPart(ref hash, action);
        var namesEntity = AddPart(ref hash, entityType) | AddPart(ref hash, entityId);
        AddPart(ref hash, namesEntity ? null : details);
        AddPart(ref hash, isSuccess ? null : errorMessage);
        AddChar(ref hash, isSuccess ? '1' : '0');
        return unchecked((long)hash);
    }

    /// <summary>Adds the part and a separator. True when the part had a letter or digit in it.</summary>
    private static bool AddPart(ref ulong hash, string? part)
    {
        var hasContent = false;
        foreach (var character in part.AsSpan())
        {
            if (!char.IsLetterOrDigit(character))
                continue;

            hasContent = true;
            AddChar(ref hash, char.ToUpperInvariant(character));
        }

        AddChar(ref hash, '\u001F');
        return hasContent;
    }

    private static void AddChar(ref ulong hash, char character)
    {
        unchecked
        {
            hash = (hash ^ (byte)character) * Prime;
            hash = (hash ^ (byte)(character >> 8)) * Prime;
        }
    }
}

/// <summary>
/// Drops the repeats from audit rows read newest first. A row is a repeat when a row with its key was
/// kept no more than <see cref="AuditDuplicateRule.Window"/> after it.
/// </summary>
public sealed class AuditDuplicateFilter
{
    private const int SweepFrom = 4096;

    private readonly Dictionary<long, DateTime> _kept = [];
    private int _sweepAt = SweepFrom;

    public bool Keep(long key, DateTime timestamp)
    {
        if (_kept.TryGetValue(key, out var newer) && newer - timestamp <= AuditDuplicateRule.Window)
            return false;

        // The rows only get older, so a key kept longer ago than the window can never match again.
        if (_kept.Count >= _sweepAt)
        {
            foreach (var (staleKey, keptAt) in _kept)
            {
                if (keptAt - timestamp > AuditDuplicateRule.Window)
                    _kept.Remove(staleKey);
            }

            _sweepAt = Math.Max(SweepFrom, _kept.Count * 2);
        }

        _kept[key] = timestamp;
        return true;
    }
}
