using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ShopInventory.Migrations
{
    /// <inheritdoc />
    public partial class AddRepBudgets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RepBudgetChains",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    RepUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedByName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepBudgetChains", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RepBudgetStores",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ChainId = table.Column<int>(type: "integer", nullable: false),
                    Label = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    CardCode = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepBudgetStores", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RepBudgetStores_RepBudgetChains_ChainId",
                        column: x => x.ChainId,
                        principalTable: "RepBudgetChains",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RepBudgetMonths",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StoreId = table.Column<int>(type: "integer", nullable: false),
                    Month = table.Column<DateTime>(type: "date", nullable: false),
                    Budget = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    UpdatedByName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepBudgetMonths", x => x.Id);
                    table.CheckConstraint("CK_RepBudgetMonths_Budget_NotNegative", "\"Budget\" >= 0");
                    table.ForeignKey(
                        name: "FK_RepBudgetMonths_RepBudgetStores_StoreId",
                        column: x => x.StoreId,
                        principalTable: "RepBudgetStores",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RepBudgetChains_Name",
                table: "RepBudgetChains",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepBudgetChains_RepUserId",
                table: "RepBudgetChains",
                column: "RepUserId");

            migrationBuilder.CreateIndex(
                name: "IX_RepBudgetMonths_Month",
                table: "RepBudgetMonths",
                column: "Month");

            migrationBuilder.CreateIndex(
                name: "IX_RepBudgetMonths_StoreId_Month",
                table: "RepBudgetMonths",
                columns: new[] { "StoreId", "Month" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepBudgetStores_CardCode",
                table: "RepBudgetStores",
                column: "CardCode");

            migrationBuilder.CreateIndex(
                name: "IX_RepBudgetStores_ChainId_Label",
                table: "RepBudgetStores",
                columns: new[] { "ChainId", "Label" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RepBudgetMonths");

            migrationBuilder.DropTable(
                name: "RepBudgetStores");

            migrationBuilder.DropTable(
                name: "RepBudgetChains");
        }
    }
}
