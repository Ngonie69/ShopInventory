using ShopInventory.Web.Common;
using ShopInventory.Web.Models;
using Xunit;

namespace ShopInventory.Tests;

/// <summary>
/// What /warehouse-stock shows a sales rep: which warehouses count as DIS or CM, which items count as
/// held, the figures per warehouse and across them, and the batch list.
/// </summary>
public sealed class SalesWarehouseStockTests
{
    [Theory]
    [InlineData("DISPCH", "DIS")]
    [InlineData("dispyog", "DIS")]
    [InlineData(" DISPICE ", "DIS")]
    [InlineData("CMFS", "CM")]
    [InlineData("CMFS1", "CM")]
    [InlineData("KEFSHOP", null)]
    [InlineData("CORMACH", null)]
    [InlineData("VAN001", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_warehouse_counts_by_its_code_prefix(string? code, string? group)
    {
        Assert.Equal(group, SalesWarehouseStock.GroupOf(code));
        Assert.Equal(group is not null, SalesWarehouseStock.IsSalesWarehouse(code));
    }

    [Fact]
    public void Warehouses_are_the_active_dis_and_cm_ones_dispatch_first()
    {
        var list = SalesWarehouseStock.Warehouses(
        [
            Warehouse("KEFSHOP", "Kefalos Shop"),
            Warehouse("CMFS1", "CM second"),
            Warehouse("DISPYOG", "Dispatch Yoghurt"),
            Warehouse("CMFS", null),
            Warehouse("DISPCH", "Dispatch Cheese"),
            Warehouse("DISOLD", "Closed", active: false),
            Warehouse("dispch", "Duplicate")
        ]);

        Assert.Equal(["DISPCH", "DISPYOG", "CMFS", "CMFS1"], list.Select(w => w.Code));
        Assert.Equal(["DIS", "DIS", "CM", "CM"], list.Select(w => w.Group));
        Assert.Equal("Dispatch Cheese", list[0].Name);
        // No name in SAP reads as the code rather than as nothing.
        Assert.Equal("CMFS", list[2].Name);
    }

    [Fact]
    public void An_item_is_held_where_it_has_stock_on_hand_or_committed()
    {
        var items = SalesWarehouseStock.Items(
            new Dictionary<string, IReadOnlyList<ProductDto>>
            {
                ["DISPCH"] = [Row("CHD1K", "Cheddar 1kg", 412, 96), Row("YOG500", "Yoghurt 500ml", 0, 0)],
                ["CMFS"] = [Row("CHD1K", "Cheddar 1kg", 38, 0), Row("FET400", "Feta 400g", 0, 6)],
                ["DISPYOG"] = [Row("YOG500", "Yoghurt 500ml", 380, 120), Row("MILK", "Milk 2L", 0, 0)]
            },
            ["DISPCH", "DISPYOG", "CMFS"]);

        // The milk is at zero everywhere, so it is not listed; the yoghurt's zero row in DISPCH is not a holding.
        Assert.Equal(["Cheddar 1kg", "Feta 400g", "Yoghurt 500ml"], items.Select(item => item.Name));

        var cheddar = items[0];
        Assert.Equal(["DISPCH", "CMFS"], cheddar.Holdings.Select(holding => holding.Warehouse));
        Assert.Null(cheddar.In("DISPYOG"));

        var yoghurt = items[2];
        Assert.Equal(["DISPYOG"], yoghurt.Holdings.Select(holding => holding.Warehouse));

        // Committed with nothing on hand is still held: it is out of stock there.
        var feta = items[1];
        Assert.Equal(SalesStockStatus.OutOfStock, feta.Figures("CMFS")!.Status);
    }

    [Fact]
    public void Figures_are_one_warehouse_or_the_sum_across_all()
    {
        var cheddar = Assert.Single(SalesWarehouseStock.Items(
            new Dictionary<string, IReadOnlyList<ProductDto>>
            {
                ["DISPCH"] = [Row("CHD1K", "Cheddar 1kg", 412, 96)],
                ["CMFS"] = [Row("CHD1K", "Cheddar 1kg", 38, 0)],
                ["CMFS1"] = [Row("CHD1K", "Cheddar 1kg", 12, 4)]
            },
            ["DISPCH", "CMFS", "CMFS1"]));

        var all = cheddar.Figures(null)!;
        Assert.Equal(462m, all.OnHand);
        Assert.Equal(100m, all.Committed);

        var dispatch = cheddar.Figures("dispch")!;
        Assert.Equal(412m, dispatch.OnHand);
        Assert.Equal(96m, dispatch.Committed);

        Assert.Null(cheddar.Figures("DISPYOG"));
    }

    [Theory]
    [InlineData(10, 4, SalesStockStatus.InStock)]
    // Committed plays no part: SAP's runs far above on hand in these warehouses.
    [InlineData(5, 5, SalesStockStatus.InStock)]
    [InlineData(3, 8, SalesStockStatus.InStock)]
    [InlineData(0, 0, SalesStockStatus.OutOfStock)]
    [InlineData(0, 6, SalesStockStatus.OutOfStock)]
    [InlineData(-2, 0, SalesStockStatus.OutOfStock)]
    public void Status_follows_on_hand(decimal onHand, decimal committed, SalesStockStatus status)
    {
        Assert.Equal(status, new SalesStockFigures(onHand, committed).Status);
        Assert.Equal(status, new SalesStockHolding("DISPCH", onHand, committed).Status);
    }

    [Fact]
    public void Holdings_follow_the_page_order_not_the_read_order()
    {
        var item = Assert.Single(SalesWarehouseStock.Items(
            new Dictionary<string, IReadOnlyList<ProductDto>>
            {
                ["CMFS"] = [Row("HAL250", "Halloumi 250g", 30, 12)],
                ["DISPCH"] = [Row("HAL250", "Halloumi 250g", 196, 40)]
            },
            ["DISPCH", "CMFS"]));

        Assert.Equal(["DISPCH", "CMFS"], item.Holdings.Select(holding => holding.Warehouse));
    }

    [Fact]
    public void Batches_run_soonest_expiry_first_and_leave_out_empty_ones()
    {
        var batches = SalesWarehouseStock.Batches(
        [
            ("DISPCH", [Batch("CH-261128", 192, "2027-02-28"), Batch("CH-261114", 220, "2027-02-14T00:00:00Z"), Batch("CH-EMPTY", 0, "2026-12-01")]),
            ("CMFS", [Batch("CH-261030", 38, "2027-01-30"), Batch("CH-NODATE", 5, null)])
        ]);

        Assert.Equal(["CH-261030", "CH-261114", "CH-261128", "CH-NODATE"], batches.Select(batch => batch.Batch));
        Assert.Equal("CMFS", batches[0].Warehouse);
        Assert.Equal(new DateTime(2027, 2, 14), batches[1].Expiry);
        Assert.Null(batches[3].Expiry);
    }

    [Theory]
    [InlineData(null, BatchExpiry.None)]
    [InlineData("2026-12-07", BatchExpiry.Expired)]
    [InlineData("2026-12-08", BatchExpiry.Soon)]
    [InlineData("2026-12-22", BatchExpiry.Soon)]
    [InlineData("2026-12-23", BatchExpiry.Later)]
    public void A_batch_is_flagged_when_it_has_expired_or_expires_within_two_weeks(string? expiry, BatchExpiry expected)
    {
        var today = new DateTime(2026, 12, 8, 10, 42, 0);
        Assert.Equal(expected, SalesWarehouseStock.ExpiryOf(SalesWarehouseStock.ParseDate(expiry), today));
    }

    private static WarehouseDto Warehouse(string code, string? name, bool active = true) =>
        new() { WarehouseCode = code, WarehouseName = name, IsActive = active };

    private static ProductDto Row(string code, string name, decimal onHand, decimal committed) =>
        new() { ItemCode = code, ItemName = name, UoM = "Each", QuantityInStock = onHand, QuantityCommitted = committed };

    private static BatchDto Batch(string number, decimal quantity, string? expiry) =>
        new() { BatchNumber = number, Quantity = quantity, ExpiryDate = expiry };
}
