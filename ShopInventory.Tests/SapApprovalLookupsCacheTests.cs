using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Features.CreditNoteApprovals;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// How long the approval pages keep what they name rows by. Users and templates are only names, so they
/// are kept for a working day; stages carry the approvers a decision is checked against, so they keep
/// the ten minutes every lookup used to have. Until 2026-12-07 the names lived ten minutes too, and with
/// each page opened about every eight to twelve minutes most loads read them all from SAP again.
/// </summary>
public sealed class SapApprovalLookupsCacheTests : IDisposable
{
    private readonly ManualClock _clock = new();
    private readonly MemoryCache _cache;
    private readonly Dictionary<string, int> _reads = [];

    public SapApprovalLookupsCacheTests()
    {
        _cache = new MemoryCache(new MemoryCacheOptions { Clock = _clock });
    }

    public void Dispose() => _cache.Dispose();

    private sealed class ManualClock : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 7, 6, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task Users_and_templates_are_read_once_in_a_working_day()
    {
        var lookups = CreateLookups();

        await ReadNamesAsync(lookups);
        _clock.UtcNow += TimeSpan.FromHours(11);
        await ReadNamesAsync(lookups);

        Assert.Equal(1, Reads(nameof(ISAPServiceLayerClient.GetSapUserAsync)));
        Assert.Equal(1, Reads(nameof(ISAPServiceLayerClient.GetSapUserByCodeAsync)));
        Assert.Equal(1, Reads(nameof(ISAPServiceLayerClient.GetApprovalTemplateAsync)));
    }

    [Fact]
    public async Task Users_and_templates_are_read_again_after_twelve_hours()
    {
        var lookups = CreateLookups();

        await ReadNamesAsync(lookups);
        _clock.UtcNow += SapApprovalLookups.NameLifetime + TimeSpan.FromMinutes(1);
        await ReadNamesAsync(lookups);

        Assert.Equal(2, Reads(nameof(ISAPServiceLayerClient.GetSapUserAsync)));
        Assert.Equal(2, Reads(nameof(ISAPServiceLayerClient.GetSapUserByCodeAsync)));
        Assert.Equal(2, Reads(nameof(ISAPServiceLayerClient.GetApprovalTemplateAsync)));
    }

    [Fact]
    public async Task Stages_are_read_again_after_ten_minutes_so_a_change_to_their_approvers_shows()
    {
        var lookups = CreateLookups();

        await ReadStagesAsync(lookups);
        _clock.UtcNow += TimeSpan.FromMinutes(9);
        await ReadStagesAsync(lookups);

        Assert.Equal(1, Reads(nameof(ISAPServiceLayerClient.GetApprovalStageAsync)));
        Assert.Equal(1, Reads(nameof(ISAPServiceLayerClient.GetApprovalStagesByNameAsync)));

        _clock.UtcNow += TimeSpan.FromMinutes(2);
        await ReadStagesAsync(lookups);

        Assert.Equal(2, Reads(nameof(ISAPServiceLayerClient.GetApprovalStageAsync)));
        Assert.Equal(2, Reads(nameof(ISAPServiceLayerClient.GetApprovalStagesByNameAsync)));
    }

    [Fact]
    public async Task A_user_SAP_does_not_have_is_asked_about_again_after_a_minute()
    {
        var lookups = CreateLookups();

        Assert.Null(await lookups.GetUserAsync(404, CancellationToken.None));
        _clock.UtcNow += TimeSpan.FromSeconds(50);
        Assert.Null(await lookups.GetUserAsync(404, CancellationToken.None));

        Assert.Equal(1, Reads(nameof(ISAPServiceLayerClient.GetSapUserAsync)));

        _clock.UtcNow += TimeSpan.FromSeconds(20);
        Assert.Null(await lookups.GetUserAsync(404, CancellationToken.None));

        Assert.Equal(2, Reads(nameof(ISAPServiceLayerClient.GetSapUserAsync)));
    }

    private static async Task ReadNamesAsync(SapApprovalLookups lookups)
    {
        Assert.Equal("Tendai", (await lookups.GetUserAsync(12, CancellationToken.None))?.UserName);
        Assert.Equal(1, (await lookups.GetServiceApproverAsync(CancellationToken.None))?.InternalKey);
        Assert.Equal("Returns", (await lookups.GetTemplateAsync(7, CancellationToken.None))?.Name);
    }

    private static async Task ReadStagesAsync(SapApprovalLookups lookups)
    {
        Assert.Equal("Factory Washbay", (await lookups.GetStageAsync(3, CancellationToken.None))?.Name);
        Assert.Single(await lookups.GetStagesByNameAsync(["Factory Washbay"], CancellationToken.None));
    }

    private int Reads(string method) => _reads.GetValueOrDefault(method);

    private SapApprovalLookups CreateLookups()
    {
        var stage = new SAPApprovalStage
        {
            Code = 3,
            Name = "Factory Washbay",
            ApprovalStageApprovers = [new SAPApprovalStageApprover { UserID = 1 }]
        };

        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            _reads[method.Name] = _reads.GetValueOrDefault(method.Name) + 1;
            return method.Name switch
            {
                nameof(ISAPServiceLayerClient.GetSapUserAsync) => Task.FromResult<SAPUser?>((int)args![0]! == 12
                    ? new SAPUser { InternalKey = 12, UserCode = "tendai", UserName = "Tendai" }
                    : null),
                nameof(ISAPServiceLayerClient.GetSapUserByCodeAsync) =>
                    Task.FromResult<SAPUser?>(new SAPUser { InternalKey = 1, UserCode = "manager", UserName = "Service approver" }),
                nameof(ISAPServiceLayerClient.GetApprovalTemplateAsync) =>
                    Task.FromResult<SAPApprovalTemplate?>(new SAPApprovalTemplate { Code = 7, Name = "Returns" }),
                nameof(ISAPServiceLayerClient.GetApprovalStageAsync) => Task.FromResult<SAPApprovalStage?>(stage),
                nameof(ISAPServiceLayerClient.GetApprovalStagesByNameAsync) => Task.FromResult(new List<SAPApprovalStage> { stage }),
                _ => null
            };
        });

        return new SapApprovalLookups(sap, _cache, Options.Create(new SAPSettings { Username = "manager" }));
    }
}
