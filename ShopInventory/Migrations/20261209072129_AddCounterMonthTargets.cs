using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddCounterMonthTargets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CounterMonthTargets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Month = table.Column<DateTime>(type: "date", nullable: false),
                    Business = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    OutletCode = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Label = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    TargetExclVat = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    TargetInclVat = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    TargetDays = table.Column<int>(type: "integer", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedByName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CounterMonthTargets", x => x.Id);
                    table.CheckConstraint("CK_CounterMonthTargets_TargetDays_Range", "\"TargetDays\" BETWEEN 1 AND 31");
                    table.CheckConstraint("CK_CounterMonthTargets_TargetExclVat_NotNegative", "\"TargetExclVat\" >= 0");
                    table.CheckConstraint("CK_CounterMonthTargets_TargetInclVat_Positive", "\"TargetInclVat\" > 0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_CounterMonthTargets_Month_Business_OutletCode",
                table: "CounterMonthTargets",
                columns: new[] { "Month", "Business", "OutletCode" },
                unique: true);

            // December 2026, as management's revised target sheet of 9 December states it: $185,000 for the
            // shops and $215,000 for vending before VAT, at 15.5%. The vending centres and Machipisa shop are
            // spread over all 31 days; the Factory, Graniteside and Bulawayo shops over 26. Seeded here rather
            // than at start-up, so a target an admin changes on the targets page stays changed.
            migrationBuilder.Sql("""
                INSERT INTO "CounterMonthTargets"
                    ("Month", "Business", "OutletCode", "Label", "TargetExclVat", "TargetInclVat", "TargetDays", "SortOrder", "UpdatedByName", "CreatedAt")
                VALUES
                    ('2026-12-01', 'shops',   'KEFSHOP',  'Kefalos Factory Shop',        108627.02, 125464.21, 26, 1, 'seed', now()),
                    ('2026-12-01', 'shops',   'CORMACH2', 'Cortina Machipisa Shop',       37086.16,  42834.51, 31, 2, 'seed', now()),
                    ('2026-12-01', 'shops',   'KEFGRS',   'Kefalos Graniteside Shop',     29903.33,  34538.35, 26, 3, 'seed', now()),
                    ('2026-12-01', 'shops',   'KEFBYS',   'Kefalos Bulawayo Shop',         9383.49,  10837.93, 26, 4, 'seed', now()),
                    ('2026-12-01', 'vending', 'COR008',   'Cortina Bulawayo Vending',     88831.23, 102600.07, 31, 1, 'seed', now()),
                    ('2026-12-01', 'vending', 'COR006',   'Cortina Graniteside Vending',  66817.07,  77173.71, 31, 2, 'seed', now()),
                    ('2026-12-01', 'vending', 'MAC006',   'Cortina Machipisa Vending',    59351.70,  68551.22, 31, 3, 'seed', now())
                ON CONFLICT ("Month", "Business", "OutletCode") DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CounterMonthTargets");
        }
    }
}
