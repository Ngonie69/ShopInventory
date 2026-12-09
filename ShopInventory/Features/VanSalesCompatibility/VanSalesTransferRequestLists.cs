using ErrorOr;
using Microsoft.Extensions.Caching.Memory;
using ShopInventory.DTOs;

namespace ShopInventory.Features.VanSalesCompatibility;

/// <summary>
/// The transfer requests SAP lists for a van, kept for a minute, so a handset that opens its
/// stock-request list again straight away is not kept waiting on SAP a second time.
/// </summary>
public interface IVanSalesTransferRequestLists
{
    /// <summary>
    /// The van's list as SAP gave it within the last <see cref="VanSalesTransferRequestLists.Lifetime"/>,
    /// or what <paramref name="read"/> returns now. A failed read is returned and not kept.
    /// </summary>
    Task<ErrorOr<TransferRequestListResponseDto>> GetAsync(
        string warehouseCode,
        Func<CancellationToken, Task<ErrorOr<TransferRequestListResponseDto>>> read,
        CancellationToken cancellationToken);

    /// <summary>
    /// Drops the van's list, so the next open reads SAP. A read already running when this is called is
    /// not kept either.
    /// </summary>
    void Forget(string warehouseCode);
}

/// <remarks>
/// <para>
/// SAP builds each request with its lines one at a time, about 36 ms apiece, and a van's list is every
/// request into it from the last 90 days and every one still open: 398 requests and 13 s for the
/// biggest van on 9 December 2026. From 30 November to 9 December, 65 of the 116 opens came within a
/// minute of the same van's previous one, and they were 431 s of the 803 s the opens took.
/// </para>
/// <para>
/// Only SAP's list is kept. Whether a request shows as converted or closed is read from the audit log
/// on every open, so one converted or closed through this API shows at once; one changed in the B1
/// client shows within the minute. A request the van raises forgets the list, and a read that was
/// already running when it did is not kept, so the new request is on the next open.
/// </para>
/// </remarks>
public sealed class VanSalesTransferRequestLists(IMemoryCache cache, TimeProvider clock) : IVanSalesTransferRequestLists
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    // Bumped by Forget. A read that began under an older number finished after the van raised a
    // request, so its list may not have it, and it is not kept. Held together with the cache entry it
    // guards, so a Forget cannot fall between a read's check and its store.
    private readonly Dictionary<string, long> _generations = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public async Task<ErrorOr<TransferRequestListResponseDto>> GetAsync(
        string warehouseCode,
        Func<CancellationToken, Task<ErrorOr<TransferRequestListResponseDto>>> read,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        var code = Normalize(warehouseCode);
        var key = Key(code);

        if (cache.TryGetValue(key, out Kept? kept)
            && kept is not null
            && clock.GetUtcNow() - kept.ReadAt < Lifetime)
        {
            return kept.List;
        }

        long generation;
        lock (_gate)
        {
            generation = _generations.GetValueOrDefault(code);
        }

        var readAt = clock.GetUtcNow();
        var result = await read(cancellationToken);
        if (result.IsError)
        {
            return result;
        }

        lock (_gate)
        {
            if (_generations.GetValueOrDefault(code) == generation)
            {
                cache.Set(key, new Kept(result.Value, readAt), Lifetime);
            }
        }

        return result;
    }

    public void Forget(string warehouseCode)
    {
        var code = Normalize(warehouseCode);
        lock (_gate)
        {
            _generations[code] = _generations.GetValueOrDefault(code) + 1;
            cache.Remove(Key(code));
        }
    }

    private static string Normalize(string warehouseCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(warehouseCode);
        return warehouseCode.Trim();
    }

    private static string Key(string code) => $"vansales:transfer-requests:{code}";

    private sealed record Kept(TransferRequestListResponseDto List, DateTimeOffset ReadAt);
}
