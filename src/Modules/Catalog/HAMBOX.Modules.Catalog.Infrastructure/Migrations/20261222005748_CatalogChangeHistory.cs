using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HAMBOX.Modules.Catalog.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CatalogChangeHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CatalogOperations",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Source = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    UserName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    OccurredOnUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PackageJobId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FileName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    RestoredOperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogOperations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CatalogRestoreRuns",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Error = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    RestoredCount = table.Column<int>(type: "int", nullable: false),
                    SkippedCount = table.Column<int>(type: "int", nullable: false),
                    ResultOperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RequestedBy = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    RequestedOnUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    FinishedOnUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogRestoreRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CatalogChanges",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EntityType = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    EntityKey = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Label = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    RootType = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    RootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RootLabel = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    BeforeJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    AfterJson = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogChanges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CatalogChanges_CatalogOperations_OperationId",
                        column: x => x.OperationId,
                        principalSchema: "catalog",
                        principalTable: "CatalogOperations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogChanges_OperationId_Id",
                schema: "catalog",
                table: "CatalogChanges",
                columns: new[] { "OperationId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogChanges_RootId_Id",
                schema: "catalog",
                table: "CatalogChanges",
                columns: new[] { "RootId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogOperations_OccurredOnUtc",
                schema: "catalog",
                table: "CatalogOperations",
                column: "OccurredOnUtc");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogOperations_PackageJobId",
                schema: "catalog",
                table: "CatalogOperations",
                column: "PackageJobId");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogOperations_RestoredOperationId",
                schema: "catalog",
                table: "CatalogOperations",
                column: "RestoredOperationId");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogRestoreRuns_OperationId",
                schema: "catalog",
                table: "CatalogRestoreRuns",
                column: "OperationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CatalogChanges",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CatalogRestoreRuns",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CatalogOperations",
                schema: "catalog");
        }
    }
}
