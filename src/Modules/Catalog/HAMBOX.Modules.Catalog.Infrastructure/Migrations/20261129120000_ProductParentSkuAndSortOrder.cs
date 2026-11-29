using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HAMBOX.Modules.Catalog.Infrastructure.Migrations
{
    public partial class ProductParentSkuAndSortOrder : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ParentSku",
                schema: "catalog",
                table: "Products",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                schema: "catalog",
                table: "Products",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "DisplayNameAr",
                schema: "catalog",
                table: "ProductOptionGroups",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LabelAr",
                schema: "catalog",
                table: "ProductOptions",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Products_ParentSku",
                schema: "catalog",
                table: "Products",
                column: "ParentSku",
                unique: true,
                filter: "[ParentSku] IS NOT NULL");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Products_ParentSku",
                schema: "catalog",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "LabelAr",
                schema: "catalog",
                table: "ProductOptions");

            migrationBuilder.DropColumn(
                name: "DisplayNameAr",
                schema: "catalog",
                table: "ProductOptionGroups");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                schema: "catalog",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "ParentSku",
                schema: "catalog",
                table: "Products");
        }
    }
}
