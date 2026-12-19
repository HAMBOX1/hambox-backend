using System;
using HAMBOX.Modules.Commerce.Application.Options;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HAMBOX.Modules.Commerce.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDotOtpGateway : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "VerifiedAmount",
                schema: "commerce",
                table: "PaymentAttempts",
                type: "decimal(18,3)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "ExpectedAmount",
                schema: "commerce",
                table: "PaymentAttempts",
                type: "decimal(18,3)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OtpExpiresOnUtc",
                schema: "commerce",
                table: "PaymentAttempts",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OtpSendCount",
                schema: "commerce",
                table: "PaymentAttempts",
                type: "int",
                nullable: false,
                defaultValue: 0);

            // DOT OTP wallets gateway (Jordan first). Seeded disabled, in staging mode, with no
            // credentials; an admin fills PartnerId/ServiceId/username/password and enables it.
            migrationBuilder.InsertData(
                schema: "commerce",
                table: "PaymentGatewayConfigurations",
                columns: new[] { "Id", "GatewayKey", "DisplayName", "IsEnabled", "IsTestMode", "BaseUrl", "AdditionalConfigJson", "ModifiedOnUtc", "CreatedOnUtc" },
                values: new object[] { new Guid("40000000-0000-0000-0000-000000000005"), "dototp", "DOT OTP Wallets", false, true, "https://dot-jo.biz", DotOtpConfigDefaults.JordanSeedJson, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                schema: "commerce",
                table: "PaymentGatewayConfigurations",
                keyColumn: "Id",
                keyValue: new Guid("40000000-0000-0000-0000-000000000005"));

            migrationBuilder.DropColumn(
                name: "OtpExpiresOnUtc",
                schema: "commerce",
                table: "PaymentAttempts");

            migrationBuilder.DropColumn(
                name: "OtpSendCount",
                schema: "commerce",
                table: "PaymentAttempts");

            migrationBuilder.AlterColumn<decimal>(
                name: "VerifiedAmount",
                schema: "commerce",
                table: "PaymentAttempts",
                type: "decimal(18,2)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,3)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "ExpectedAmount",
                schema: "commerce",
                table: "PaymentAttempts",
                type: "decimal(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,3)");
        }
    }
}
