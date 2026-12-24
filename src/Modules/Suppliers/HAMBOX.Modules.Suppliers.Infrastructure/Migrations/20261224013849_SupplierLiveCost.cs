using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HAMBOX.Modules.Suppliers.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SupplierLiveCost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "UseLiveCost",
                schema: "suppliers",
                table: "Suppliers",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "LiveCost",
                schema: "suppliers",
                table: "SupplierProductAvailabilities",
                type: "decimal(18,4)",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LiveCostCheckedAtUtc",
                schema: "suppliers",
                table: "SupplierProductAvailabilities",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LiveCostCurrency",
                schema: "suppliers",
                table: "SupplierProductAvailabilities",
                type: "nvarchar(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PendingCost",
                schema: "suppliers",
                table: "SupplierProductAvailabilities",
                type: "decimal(18,4)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingCostCurrency",
                schema: "suppliers",
                table: "SupplierProductAvailabilities",
                type: "nvarchar(3)",
                maxLength: 3,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UseLiveCost",
                schema: "suppliers",
                table: "Suppliers");

            migrationBuilder.DropColumn(
                name: "LiveCost",
                schema: "suppliers",
                table: "SupplierProductAvailabilities");

            migrationBuilder.DropColumn(
                name: "LiveCostCheckedAtUtc",
                schema: "suppliers",
                table: "SupplierProductAvailabilities");

            migrationBuilder.DropColumn(
                name: "LiveCostCurrency",
                schema: "suppliers",
                table: "SupplierProductAvailabilities");

            migrationBuilder.DropColumn(
                name: "PendingCost",
                schema: "suppliers",
                table: "SupplierProductAvailabilities");

            migrationBuilder.DropColumn(
                name: "PendingCostCurrency",
                schema: "suppliers",
                table: "SupplierProductAvailabilities");
        }
    }
}
