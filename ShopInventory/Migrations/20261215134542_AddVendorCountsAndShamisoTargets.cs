using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddVendorCountsAndShamisoTargets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Vendors",
                table: "CounterMonthTargets",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProductLineMonthTargets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Month = table.Column<DateTime>(type: "date", nullable: false),
                    OutletCode = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    ItemCode = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Units = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedByName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductLineMonthTargets", x => x.Id);
                    table.CheckConstraint("CK_ProductLineMonthTargets_Units_Positive", "\"Units\" > 0");
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_CounterMonthTargets_Vendors_Positive",
                table: "CounterMonthTargets",
                sql: "\"Vendors\" IS NULL OR \"Vendors\" > 0");

            migrationBuilder.CreateIndex(
                name: "IX_ProductLineMonthTargets_Month_OutletCode_ItemCode",
                table: "ProductLineMonthTargets",
                columns: new[] { "Month", "OutletCode", "ItemCode" },
                unique: true);

            // December 2026, as Takapiwa Chikonyora's email of 10 December sets it. The vending target is
            // shared evenly over the 168 vendors the centres have — Bulawayo 55, Graniteside 65, Machipisa 48 —
            // $1,478.12 each with VAT, rather than by November's contribution. Only a centre still on the
            // seeded figure is moved, so a target an admin has since changed stays changed.
            migrationBuilder.Sql("""
                UPDATE "CounterMonthTargets" AS target
                SET "Vendors" = split.vendors,
                    "TargetExclVat" = split.excl,
                    "TargetInclVat" = split.incl,
                    "UpdatedByName" = 'seed',
                    "UpdatedAt" = now()
                FROM (VALUES
                    ('COR008', 55, 70386.90, 81296.87, 102600.07),
                    ('COR006', 65, 83184.53, 96078.12,  77173.71),
                    ('MAC006', 48, 61428.57, 70950.00,  68551.22)
                ) AS split (code, vendors, excl, incl, seeded)
                WHERE target."Month" = '2026-12-01'
                  AND target."Business" = 'vending'
                  AND target."OutletCode" = split.code
                  AND target."TargetInclVat" = split.seeded;
                """);

            // The shops' Shamiso units for December 2026, per shop and flavour, from the same email:
            // Vanilla ICS024, Blueberry ICS025, Bubblegum ICS026, Banana ICS027.
            migrationBuilder.Sql("""
                INSERT INTO "ProductLineMonthTargets" ("Month", "OutletCode", "ItemCode", "Units", "UpdatedByName", "CreatedAt")
                VALUES
                    ('2026-12-01', 'KEFBYS',   'ICS024', 150, 'seed', now()),
                    ('2026-12-01', 'KEFBYS',   'ICS025',  40, 'seed', now()),
                    ('2026-12-01', 'KEFBYS',   'ICS026',  40, 'seed', now()),
                    ('2026-12-01', 'KEFBYS',   'ICS027',  60, 'seed', now()),
                    ('2026-12-01', 'CORMACH2', 'ICS024', 200, 'seed', now()),
                    ('2026-12-01', 'CORMACH2', 'ICS025', 120, 'seed', now()),
                    ('2026-12-01', 'CORMACH2', 'ICS026', 120, 'seed', now()),
                    ('2026-12-01', 'CORMACH2', 'ICS027', 140, 'seed', now()),
                    ('2026-12-01', 'KEFSHOP',  'ICS024', 320, 'seed', now()),
                    ('2026-12-01', 'KEFSHOP',  'ICS025', 130, 'seed', now()),
                    ('2026-12-01', 'KEFSHOP',  'ICS026', 150, 'seed', now()),
                    ('2026-12-01', 'KEFSHOP',  'ICS027', 250, 'seed', now()),
                    ('2026-12-01', 'KEFGRS',   'ICS024', 200, 'seed', now()),
                    ('2026-12-01', 'KEFGRS',   'ICS025', 100, 'seed', now()),
                    ('2026-12-01', 'KEFGRS',   'ICS026', 120, 'seed', now()),
                    ('2026-12-01', 'KEFGRS',   'ICS027', 130, 'seed', now())
                ON CONFLICT ("Month", "OutletCode", "ItemCode") DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProductLineMonthTargets");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CounterMonthTargets_Vendors_Positive",
                table: "CounterMonthTargets");

            migrationBuilder.DropColumn(
                name: "Vendors",
                table: "CounterMonthTargets");
        }
    }
}
