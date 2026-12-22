using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HAMBOX.Modules.Catalog.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class VariantOwnContent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AdditionalDescriptionAr",
                schema: "catalog",
                table: "ProductVariants",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CategoryId",
                schema: "catalog",
                table: "ProductVariants",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DescriptionAr",
                schema: "catalog",
                table: "ProductVariants",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DescriptionEn",
                schema: "catalog",
                table: "ProductVariants",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ExemptMembersFromPurchaseLimits",
                schema: "catalog",
                table: "ProductVariants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HasOwnCategories",
                schema: "catalog",
                table: "ProductVariants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HasOwnCollections",
                schema: "catalog",
                table: "ProductVariants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HasOwnLimits",
                schema: "catalog",
                table: "ProductVariants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ImageUrl",
                schema: "catalog",
                table: "ProductVariants",
                type: "nvarchar(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxQuantityPerOrder",
                schema: "catalog",
                table: "ProductVariants",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxQuantityPerUserPerDay",
                schema: "catalog",
                table: "ProductVariants",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameAr",
                schema: "catalog",
                table: "ProductVariants",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameEn",
                schema: "catalog",
                table: "ProductVariants",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresManualReview",
                schema: "catalog",
                table: "ProductVariants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "MovedToProductId",
                schema: "catalog",
                table: "Products",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "VariantCategories",
                schema: "catalog",
                columns: table => new
                {
                    VariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CategoryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VariantCategories", x => new { x.VariantId, x.CategoryId });
                    table.ForeignKey(
                        name: "FK_VariantCategories_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalSchema: "catalog",
                        principalTable: "ProductVariants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VariantCollectionItems",
                schema: "catalog",
                columns: table => new
                {
                    VariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CollectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VariantCollectionItems", x => new { x.VariantId, x.CollectionId });
                    table.ForeignKey(
                        name: "FK_VariantCollectionItems_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalSchema: "catalog",
                        principalTable: "ProductVariants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VariantFilters",
                schema: "catalog",
                columns: table => new
                {
                    VariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FilterId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VariantFilters", x => new { x.VariantId, x.FilterId });
                    table.ForeignKey(
                        name: "FK_VariantFilters_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalSchema: "catalog",
                        principalTable: "ProductVariants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VariantFilterValues",
                schema: "catalog",
                columns: table => new
                {
                    VariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FilterValueId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FilterId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VariantFilterValues", x => new { x.VariantId, x.FilterValueId });
                    table.ForeignKey(
                        name: "FK_VariantFilterValues_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalSchema: "catalog",
                        principalTable: "ProductVariants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProductVariants_CategoryId",
                schema: "catalog",
                table: "ProductVariants",
                column: "CategoryId",
                filter: "[CategoryId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_VariantCategories_CategoryId",
                schema: "catalog",
                table: "VariantCategories",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_VariantCollectionItems_CollectionId",
                schema: "catalog",
                table: "VariantCollectionItems",
                column: "CollectionId");

            migrationBuilder.CreateIndex(
                name: "IX_VariantFilters_FilterId",
                schema: "catalog",
                table: "VariantFilters",
                column: "FilterId");

            migrationBuilder.CreateIndex(
                name: "IX_VariantFilterValues_FilterId_FilterValueId",
                schema: "catalog",
                table: "VariantFilterValues",
                columns: new[] { "FilterId", "FilterValueId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VariantCategories",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "VariantCollectionItems",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "VariantFilters",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "VariantFilterValues",
                schema: "catalog");

            migrationBuilder.DropIndex(
                name: "IX_ProductVariants_CategoryId",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "AdditionalDescriptionAr",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "CategoryId",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "DescriptionAr",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "DescriptionEn",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "ExemptMembersFromPurchaseLimits",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "HasOwnCategories",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "HasOwnCollections",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "HasOwnLimits",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "ImageUrl",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "MaxQuantityPerOrder",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "MaxQuantityPerUserPerDay",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "NameAr",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "NameEn",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "RequiresManualReview",
                schema: "catalog",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "MovedToProductId",
                schema: "catalog",
                table: "Products");
        }
    }
}
