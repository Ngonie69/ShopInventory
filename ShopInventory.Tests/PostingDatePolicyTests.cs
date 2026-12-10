using System.Text.Json;
using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Common.Idempotency;
using ShopInventory.Data;
using ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale;
using ShopInventory.Features.DesktopIntegration.Commands.UpdatePostingDatePolicy;
using ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;
using ShopInventory.Hubs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// A till may choose the day its sale is posted to SAP under, but only while an admin has switched it on
/// from Web → Settings, for every business partner or only for those listed. Off, every sale posts on the
/// day it was sold.
/// </summary>
public sealed class PostingDatePolicyTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 9, 25);

    private readonly SqliteConnection _connection;
    private readonly List<(string Group, string Method, object?[] Args)> _sent = [];
    private bool _hubThrows;

    public PostingDatePolicyTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        using var context = NewContext();
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    // ---------------------------------------------------------------
    // The rule
    // ---------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2026-09-25")]
    public void No_date_or_today_posts_on_the_day_of_sale_whatever_the_switch_says(string? requested)
    {
        Assert.Null(CreateDesktopSaleHandler.ResolvePostingDate(requested, Today, customDatesAllowed: false).Value);
        Assert.Null(CreateDesktopSaleHandler.ResolvePostingDate(requested, Today, customDatesAllowed: true).Value);
    }

    [Fact]
    public void An_earlier_day_is_used_when_the_switch_is_on()
    {
        var result = CreateDesktopSaleHandler.ResolvePostingDate("2026-09-20", Today, customDatesAllowed: true);

        Assert.Equal(new DateTime(2026, 9, 20), result.Value);
    }

    [Fact]
    public void An_earlier_day_is_refused_not_replaced_when_the_switch_is_off()
    {
        var result = CreateDesktopSaleHandler.ResolvePostingDate("2026-09-20", Today, customDatesAllowed: false);

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.PostingDateNotAllowed", result.FirstError.Code);
        // A 400, so the till shows the cashier the reason rather than "it may or may not have been created".
        Assert.Equal(ErrorType.Validation, result.FirstError.Type);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_later_day_is_refused_even_with_the_switch_on(bool allowed)
    {
        var result = CreateDesktopSaleHandler.ResolvePostingDate("2026-09-26", Today, allowed);

        Assert.Equal("DesktopSales.PostingDateInFuture", result.FirstError.Code);
    }

    [Fact]
    public void A_partner_the_switch_does_not_cover_is_told_so_under_the_same_code()
    {
        var result = CreateDesktopSaleHandler.ResolvePostingDate(
            "2026-09-20", Today, customDatesAllowed: false, notCoveredCardCode: "CIS006");

        Assert.Equal("DesktopSales.PostingDateNotAllowed", result.FirstError.Code);
        Assert.Equal(ErrorType.Validation, result.FirstError.Type);
        Assert.Contains("not switched on for CIS006", result.FirstError.Description);
        Assert.Contains("add CIS006", result.FirstError.Description);
    }

    [Theory]
    [InlineData("2026-09-20", true)]
    [InlineData("2026-09-25", false)]
    [InlineData(null, false)]
    [InlineData("rubbish", false)]
    public void The_switch_is_read_only_when_another_day_was_asked_for(string? requested, bool expected) =>
        Assert.Equal(expected, CreateDesktopSaleHandler.RequestsCustomPostingDate(requested, Today));

    [Theory]
    [InlineData("20/09/2026")]
    [InlineData("2026-9-20")]
    [InlineData("yesterday")]
    public void A_posting_date_not_in_iso_form_fails_validation(string requested)
    {
        var result = new CreateDesktopSaleValidator().Validate(new CreateDesktopSaleCommand(
            new CreateDesktopSaleRequest { PostingDate = requested, Lines = [new() { ItemCode = "ICA004", Quantity = 1 }] },
            Guid.NewGuid()));

        Assert.Contains(result.Errors, error => error.PropertyName == "Request.PostingDate");
    }

    /// <summary>
    /// The replay guard compares a request's hash with the one stored on the sale. A sale made before the
    /// field shipped must still match its own retry afterwards, so an absent date must not change the JSON.
    /// </summary>
    [Fact]
    public void An_absent_posting_date_leaves_the_idempotency_hash_as_it_was()
    {
        var request = new CreateDesktopSaleRequest { CardCode = "CIS006", Lines = [new() { ItemCode = "ICA004", Quantity = 1 }] };

        var json = JsonSerializer.Serialize(request, IdempotencyRequestHash.SerializerOptions);
        Assert.DoesNotContain("postingDate", json, StringComparison.OrdinalIgnoreCase);

        request.PostingDate = "2026-09-20";
        Assert.Contains("\"postingDate\":\"2026-09-20\"", JsonSerializer.Serialize(request, IdempotencyRequestHash.SerializerOptions));
    }

    // ---------------------------------------------------------------
    // The switch
    // ---------------------------------------------------------------

    [Fact]
    public async Task Nobody_has_saved_it_so_it_is_off()
    {
        await using var context = NewContext();

        var policy = await new GetPostingDatePolicyHandler(context).Handle(new GetPostingDatePolicyQuery(), CancellationToken.None);

        Assert.False(policy.Value.AllowCustomPostingDate);
        Assert.False(policy.Value.Enabled);
        Assert.Empty(policy.Value.BusinessPartnerCodes);
        Assert.Null(policy.Value.UpdatedAtUtc);
        Assert.Equal(AuditService.ToCAT(DateTime.UtcNow).Date, policy.Value.TodayCat);
        Assert.False(await PostingDatePolicyKeys.IsAllowedAsync(context, "CIS006", CancellationToken.None));
    }

    [Fact]
    public async Task An_admin_switches_it_on_and_off_and_is_named()
    {
        var on = await UpdateAsync(allow: true, who: "ngoni");

        Assert.True(on.AllowCustomPostingDate);
        Assert.True(on.Enabled);
        Assert.Equal("ngoni", on.UpdatedBy);
        Assert.NotNull(on.UpdatedAtUtc);
        await using (var context = NewContext())
        {
            // No list saved: every partner, as every switch saved before the list existed reads.
            Assert.True(await PostingDatePolicyKeys.IsAllowedAsync(context, "CIS006", CancellationToken.None));
            Assert.True(await PostingDatePolicyKeys.IsAllowedAsync(context, "ANY001", CancellationToken.None));
        }

        var off = await UpdateAsync(allow: false, who: "someone-else");

        Assert.False(off.AllowCustomPostingDate);
        Assert.False(off.Enabled);
        Assert.Equal("someone-else", off.UpdatedBy);
        await using (var context = NewContext())
        {
            Assert.False(await PostingDatePolicyKeys.IsAllowedAsync(context, "CIS006", CancellationToken.None));
            // Saved in place, not appended.
            Assert.Single(context.SystemConfigs, config => config.Key == PostingDatePolicyKeys.AllowCustomPostingDate);
        }
    }

    // ---------------------------------------------------------------
    // Which business partners
    // ---------------------------------------------------------------

    [Fact]
    public async Task Narrowed_to_some_partners_only_their_tills_may_choose()
    {
        await UpdateAsync(allow: true, who: "ngoni", partners: [" CIS006 ", "cis010", "CIS006", ""]);

        await using var context = NewContext();
        var saved = await PostingDatePolicyKeys.ReadAsync(context, CancellationToken.None);

        // Trimmed, blanks and repeats dropped, in code order.
        Assert.Equal(["CIS006", "cis010"], saved.BusinessPartnerCodes);
        Assert.True(saved.Allows("CIS006"));
        Assert.True(saved.Allows("CIS010"));
        Assert.False(saved.Allows("CIS007"));
        // An account that sells as nobody — an admin in the portal — is not covered by a narrowed switch.
        Assert.False(saved.Allows(null));
    }

    [Fact]
    public async Task Each_account_reads_whether_its_own_till_may_choose()
    {
        var covered = await SeedSellerAsync("borrowdale-till", "CIS006", viaShop: true);
        var notCovered = await SeedSellerAsync("avondale-till", "CIS007");
        var admin = await SeedUserAsync("admin");

        var saved = await UpdateAsync(allow: true, who: "ngoni", partners: ["CIS006"]);

        Assert.True((await GetAsync(covered)).AllowCustomPostingDate);
        Assert.False((await GetAsync(notCovered)).AllowCustomPostingDate);
        // The admin's own answer is "no", but the switch and its list are what Settings shows.
        Assert.False(saved.AllowCustomPostingDate);
        Assert.True(saved.Enabled);
        Assert.Equal(["CIS006"], saved.BusinessPartnerCodes);
        Assert.False((await GetAsync(admin)).AllowCustomPostingDate);
    }

    [Fact]
    public async Task An_empty_list_covers_every_partner_again()
    {
        await UpdateAsync(allow: true, who: "ngoni", partners: ["CIS006"]);
        var widened = await UpdateAsync(allow: null, who: "ngoni", partners: []);

        Assert.True(widened.Enabled);
        Assert.Empty(widened.BusinessPartnerCodes);
        Assert.True(widened.AllowCustomPostingDate);
    }

    [Fact]
    public async Task Flipping_the_switch_keeps_the_partners_and_changing_the_partners_keeps_the_switch()
    {
        await UpdateAsync(allow: true, who: "ngoni", partners: ["CIS006"]);

        var off = await UpdateAsync(allow: false, who: "ngoni");
        Assert.Equal(["CIS006"], off.BusinessPartnerCodes);

        // Another admin adds a partner from a page loaded before the switch went off: it stays off.
        var added = await UpdateAsync(allow: null, who: "someone-else", partners: ["CIS006", "CIS007"]);
        Assert.False(added.Enabled);
        Assert.Equal(["CIS006", "CIS007"], added.BusinessPartnerCodes);
        Assert.Equal("someone-else", added.UpdatedBy);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"CIS006\":true}")]
    [InlineData("null")]
    public async Task A_list_that_cannot_be_read_turns_the_switch_off_rather_than_open_to_all(string stored)
    {
        await using (var context = NewContext())
        {
            context.SystemConfigs.AddRange(
                Config(PostingDatePolicyKeys.AllowCustomPostingDate, "true"),
                Config(PostingDatePolicyKeys.CoveredBusinessPartners, stored));
            await context.SaveChangesAsync();
        }

        await using (var context = NewContext())
        {
            var saved = await PostingDatePolicyKeys.ReadAsync(context, CancellationToken.None);
            Assert.False(saved.On);
            Assert.False(saved.Allows("CIS006"));
        }

        // Saving a list again puts it right, and keeps the switch as it was stored.
        var mended = await UpdateAsync(allow: null, who: "ngoni", partners: ["CIS006"]);
        Assert.True(mended.Enabled);
        Assert.Equal(["CIS006"], mended.BusinessPartnerCodes);
    }

    [Fact]
    public void A_save_must_change_something()
    {
        var result = new UpdatePostingDatePolicyValidator().Validate(
            new UpdatePostingDatePolicyCommand(Guid.NewGuid(), "ngoni", null, null));

        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("CIS006", true)]
    [InlineData("ABB001 (FCA)", true)]
    [InlineData("", false)]
    [InlineData("A-CODE-LONGER-THAN-SAP", false)]
    public void A_partner_code_is_checked(string code, bool valid)
    {
        var result = new UpdatePostingDatePolicyValidator().Validate(
            new UpdatePostingDatePolicyCommand(Guid.NewGuid(), "ngoni", true, [code]));

        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public void Too_many_partners_are_refused()
    {
        var codes = Enumerable.Range(0, UpdatePostingDatePolicyValidator.MaxBusinessPartners + 1)
            .Select(i => $"C{i:00000}")
            .ToList();

        var result = new UpdatePostingDatePolicyValidator().Validate(
            new UpdatePostingDatePolicyCommand(Guid.NewGuid(), "ngoni", true, codes));

        Assert.False(result.IsValid);
    }

    [Fact]
    public void The_most_partners_allowed_fit_the_column_they_are_stored_in()
    {
        var codes = Enumerable.Range(0, UpdatePostingDatePolicyValidator.MaxBusinessPartners)
            .Select(i => $"CODE{i:00000000000}")
            .ToList();
        Assert.All(codes, code => Assert.Equal(UpdatePostingDatePolicyValidator.MaxCardCodeLength, code.Length));

        var result = new UpdatePostingDatePolicyValidator().Validate(
            new UpdatePostingDatePolicyCommand(Guid.NewGuid(), "ngoni", true, codes));

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    // ---------------------------------------------------------------
    // The push to open tills
    // ---------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_connected_till_is_told_the_moment_it_changes(bool allow)
    {
        await SeedSellerAsync("borrowdale-till", "CIS006", viaShop: true);
        await SeedSellerAsync("avondale-till", "CIS007");

        await UpdateAsync(allow, who: "ngoni");

        // Covering every partner, so both tills hear the same answer.
        Assert.Equal(allow, PushedTo("user:borrowdale-till").AllowCustomPostingDate);
        Assert.Equal(allow, PushedTo("user:avondale-till").AllowCustomPostingDate);
        Assert.All(_sent, sent => Assert.Equal(UpdatePostingDatePolicyHandler.ChangedMethodName, sent.Method));
    }

    [Fact]
    public async Task Each_till_is_told_its_own_answer_when_the_switch_covers_some_partners()
    {
        await SeedSellerAsync("borrowdale-till", "CIS006", viaShop: true);
        await SeedSellerAsync("avondale-till", "CIS007");
        await SeedSellerAsync("closed-till", "CIS006", active: false);
        await SeedUserAsync("admin");

        await UpdateAsync(allow: true, who: "ngoni", partners: ["CIS006"]);

        Assert.True(PushedTo("user:borrowdale-till").AllowCustomPostingDate);
        // Left out of the list, so its open picker locks.
        Assert.False(PushedTo("user:avondale-till").AllowCustomPostingDate);
        // Not to everyone: an account that cannot sell, or no longer may, has no picker to set.
        Assert.DoesNotContain(_sent, sent => sent.Group is "all" or "user:closed-till" or "user:admin");
    }

    [Fact]
    public async Task A_hub_that_fails_does_not_fail_the_save()
    {
        _hubThrows = true;

        await SeedSellerAsync("borrowdale-till", "CIS006");

        var saved = await UpdateAsync(allow: true, who: "ngoni");

        Assert.True(saved.AllowCustomPostingDate);
        await using var context = NewContext();
        Assert.True(await PostingDatePolicyKeys.IsAllowedAsync(context, "CIS006", CancellationToken.None));
    }

    /// <summary>
    /// The till (KefShop, <c>Models/PostingDatePolicyMDL.cs</c>) binds <c>allowCustomPostingDate</c> and
    /// <c>todayCat</c> by name. A rename here leaves every till reading "off" and locking the picker, with no
    /// error anywhere.
    /// </summary>
    [Fact]
    public void The_push_carries_the_names_the_till_reads()
    {
        var json = JsonSerializer.SerializeToElement(
            new PostingDatePolicy(true, Today, DateTime.UtcNow, "ngoni", true, ["CIS006"]),
            new JsonHubProtocolOptions().PayloadSerializerOptions);

        Assert.True(json.GetProperty("allowCustomPostingDate").GetBoolean());
        Assert.Equal(Today, json.GetProperty("todayCat").GetDateTime());
    }

    private async Task<PostingDatePolicy> UpdateAsync(bool? allow, string who, IReadOnlyList<string>? partners = null)
    {
        await using var context = NewContext();
        var mediator = StubProxy.For<IMediator>((method, args) =>
            args?[0] is GetPostingDatePolicyQuery query
                ? new GetPostingDatePolicyHandler(context).Handle(query, CancellationToken.None)
                : throw new InvalidOperationException($"Unexpected {method.Name}"));

        var result = await new UpdatePostingDatePolicyHandler(
                context,
                mediator,
                StubProxy.For<IAuditService>((_, _) => Task.CompletedTask),
                Hub(),
                NullLogger<UpdatePostingDatePolicyHandler>.Instance)
            .Handle(new UpdatePostingDatePolicyCommand(Guid.NewGuid(), who, allow, partners), CancellationToken.None);

        return result.Value;
    }

    private async Task<PostingDatePolicy> GetAsync(Guid userId)
    {
        await using var context = NewContext();
        return (await new GetPostingDatePolicyHandler(context)
            .Handle(new GetPostingDatePolicyQuery(userId), CancellationToken.None)).Value;
    }

    /// <summary>The one policy pushed to <paramref name="group"/>.</summary>
    private PostingDatePolicy PushedTo(string group) =>
        Assert.IsType<PostingDatePolicy>(Assert.Single(Assert.Single(_sent, sent => sent.Group == group).Args));

    /// <summary>A till account selling as <paramref name="cardCode"/>, on its own columns or through a shop.</summary>
    private async Task<Guid> SeedSellerAsync(string username, string cardCode, bool viaShop = false, bool active = true)
    {
        await using var context = NewContext();
        var user = NewUser(username, active);

        if (viaShop)
        {
            user.Shop = new ShopEntity
            {
                Code = $"SHOP-{username}",
                Name = username,
                BusinessPartnerCode = cardCode,
                WarehouseCode = $"WH-{username}",
                IsActive = true
            };
        }
        else
        {
            user.AssignedBusinessPartnerCode = cardCode;
            user.AssignedWarehouseCodes = JsonSerializer.Serialize(new[] { $"WH-{username}" });
        }

        context.Users.Add(user);
        await context.SaveChangesAsync();
        return user.Id;
    }

    private async Task<Guid> SeedUserAsync(string username)
    {
        await using var context = NewContext();
        var user = NewUser(username, active: true);
        user.Role = "Admin";
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return user.Id;
    }

    private static User NewUser(string username, bool active) => new()
    {
        Id = Guid.NewGuid(),
        Username = username,
        PasswordHash = "not-used-here",
        Role = "Cashier",
        IsActive = active
    };

    private static SystemConfigEntity Config(string key, string value) => new()
    {
        Key = key,
        Value = value,
        ValueType = "string",
        Category = PostingDatePolicyKeys.Category,
        UpdatedAt = DateTime.UtcNow
    };

    /// <summary>
    /// <c>Clients.Group(g).SendAsync(m, arg, ct)</c> lands on <c>IClientProxy.SendCoreAsync(m, [arg])</c>,
    /// so that is the one call recorded.
    /// </summary>
    private IHubContext<NotificationHub> Hub()
    {
        IClientProxy GroupProxy(string group) => StubProxy.For<IClientProxy>((method, args) =>
        {
            if (method.Name != nameof(IClientProxy.SendCoreAsync))
                throw new InvalidOperationException($"IClientProxy.{method.Name} was not expected.");
            if (_hubThrows) throw new InvalidOperationException("hub down");
            _sent.Add((group, (string)args![0]!, (object?[])args[1]!));
            return Task.CompletedTask;
        });

        // Groups(list) is recorded as one send per group, which is what SignalR delivers.
        IClientProxy GroupsProxy(IReadOnlyList<string> groups) => StubProxy.For<IClientProxy>((method, args) =>
            Task.WhenAll(groups.Select(group => GroupProxy(group).SendCoreAsync(
                (string)args![0]!, (object?[])args[1]!, CancellationToken.None))));

        var clients = StubProxy.For<IHubClients>((method, args) => method.Name switch
        {
            nameof(IHubClients.Group) => GroupProxy((string)args![0]!),
            nameof(IHubClients.Groups) when args![0] is IReadOnlyList<string> groups => GroupsProxy(groups),
            _ => throw new InvalidOperationException($"IHubClients.{method.Name} was not expected.")
        });

        return StubProxy.For<IHubContext<NotificationHub>>((method, _) => method.Name == "get_Clients"
            ? clients
            : throw new InvalidOperationException($"IHubContext.{method.Name} was not expected."));
    }

    private ApplicationDbContext NewContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
}
