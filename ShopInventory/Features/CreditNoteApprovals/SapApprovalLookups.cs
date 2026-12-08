using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.CreditNoteApprovals;

/// <remarks>
/// <para>
/// Users and templates are kept for <see cref="NameLifetime"/>, stages for <see cref="StageLifetime"/>.
/// Until 2026-12-07 all of them lived ten minutes. Each approval page is opened about once every
/// eight to twelve minutes, so most loads read the names again: on production on 2026-12-07,
/// 10:33–15:17, a held-transfers list load averaged 14.5 SAP calls where 5 do the work, and the pages
/// read SAP users 150 times and templates 117 times.
/// </para>
/// <para>
/// A user or a template is only a name to these pages (the service approver's <c>InternalKey</c>
/// aside, which SAP does not change), so a day-old copy costs nothing worse than a renamed template
/// showing its old name until the next day. A stage is not only a name: it carries its approvers. The
/// list offers no decision, and the decision handlers refuse one, on a stage that does not list the
/// service approver. Held for a day, an approver added in SAP would stay refused for a day, so stages
/// keep the short window.
/// </para>
/// </remarks>
public sealed class SapApprovalLookups(
    ISAPServiceLayerClient sap,
    IMemoryCache cache,
    IOptions<SAPSettings> settings) : ISapApprovalLookups
{
    /// <summary>How long a user or a template read from SAP is kept: a working day.</summary>
    internal static readonly TimeSpan NameLifetime = TimeSpan.FromHours(12);

    /// <summary>
    /// How long a stage, or the stages a role is scoped to, are kept. Short, because a stage's approvers
    /// decide who may click and a change made in SAP should reach the pages within minutes.
    /// </summary>
    internal static readonly TimeSpan StageLifetime = TimeSpan.FromMinutes(10);

    // A miss is held briefly too, so a list of fifty rows naming a deleted user asks SAP once, not fifty times.
    private static readonly TimeSpan MissLifetime = TimeSpan.FromMinutes(1);

    public string ServiceApproverUserCode => settings.Value.ResolveApprovalApproverUsername();

    public Task<SAPUser?> GetServiceApproverAsync(CancellationToken cancellationToken)
    {
        var userCode = ServiceApproverUserCode;
        return GetOrReadAsync(
            $"SapApproval_UserCode_{userCode}", NameLifetime, () => sap.GetSapUserByCodeAsync(userCode, cancellationToken));
    }

    public Task<SAPUser?> GetUserAsync(int internalKey, CancellationToken cancellationToken)
        => GetOrReadAsync($"SapApproval_User_{internalKey}", NameLifetime, () => sap.GetSapUserAsync(internalKey, cancellationToken));

    public Task<SAPApprovalTemplate?> GetTemplateAsync(int code, CancellationToken cancellationToken)
        => GetOrReadAsync($"SapApproval_Template_{code}", NameLifetime, () => sap.GetApprovalTemplateAsync(code, cancellationToken));

    public Task<SAPApprovalStage?> GetStageAsync(int code, CancellationToken cancellationToken)
        => GetOrReadAsync($"SapApproval_Stage_{code}", StageLifetime, () => sap.GetApprovalStageAsync(code, cancellationToken));

    public async Task<IReadOnlyList<SAPApprovalStage>> GetStagesByNameAsync(
        IReadOnlyCollection<string> names,
        CancellationToken cancellationToken)
    {
        var key = "SapApproval_StagesByName_" + string.Join(
            "|", names.Select(name => name.Trim().ToUpperInvariant()).Order(StringComparer.Ordinal));

        return await GetOrReadAsync<List<SAPApprovalStage>>(
            key, StageLifetime, async () => await sap.GetApprovalStagesByNameAsync(names, cancellationToken)) ?? [];
    }

    private async Task<T?> GetOrReadAsync<T>(string key, TimeSpan hitLifetime, Func<Task<T?>> read) where T : class
    {
        if (cache.TryGetValue(key, out object? cached))
        {
            return cached as T;
        }

        var value = await read();
        cache.Set(key, value, value is null ? MissLifetime : hitLifetime);
        return value;
    }
}
