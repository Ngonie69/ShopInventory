using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddVanRouteMonthTargets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "VanRouteMonthTargets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RouteId = table.Column<int>(type: "integer", nullable: false),
                    Month = table.Column<DateTime>(type: "date", nullable: false),
                    SalesTarget = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedByName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VanRouteMonthTargets", x => x.Id);
                    table.CheckConstraint("CK_VanRouteMonthTargets_SalesTarget_Positive", "\"SalesTarget\" > 0");
                    table.ForeignKey(
                        name: "FK_VanRouteMonthTargets_Routes_RouteId",
                        column: x => x.RouteId,
                        principalTable: "Routes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VanRouteMonthTargets_Month",
                table: "VanRouteMonthTargets",
                column: "Month");

            migrationBuilder.CreateIndex(
                name: "IX_VanRouteMonthTargets_RouteId_Month",
                table: "VanRouteMonthTargets",
                columns: new[] { "RouteId", "Month" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VanRouteMonthTargets");
        }
    }
}
