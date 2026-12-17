using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Expertise.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Contracts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Contracts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExpertOrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CustomerOrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    CityRu = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CityKk = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    VatIncluded = table.Column<bool>(type: "boolean", nullable: false),
                    PrepaymentPercent = table.Column<int>(type: "integer", nullable: false),
                    PaymentDays = table.Column<int>(type: "integer", nullable: false),
                    TermWorkingDays = table.Column<int>(type: "integer", nullable: false),
                    Executor_NameRu = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Executor_NameKk = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Executor_Bin = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    Executor_AddressRu = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Executor_AddressKk = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Executor_HeadPositionRu = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Executor_HeadPositionKk = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Executor_HeadName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Executor_RepresentedByRu = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Executor_Basis = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Executor_PowerOfAttorneyNumber = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Executor_PowerOfAttorneyDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Executor_Iik = table.Column<string>(type: "character varying(34)", maxLength: 34, nullable: false),
                    Executor_Bik = table.Column<string>(type: "character varying(11)", maxLength: 11, nullable: false),
                    Executor_BankName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Executor_Phone = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Executor_Email = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Customer_NameRu = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Customer_NameKk = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Customer_Bin = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    Customer_AddressRu = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Customer_AddressKk = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Customer_HeadPositionRu = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Customer_HeadPositionKk = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Customer_HeadName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Customer_RepresentedByRu = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Customer_Basis = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Customer_PowerOfAttorneyNumber = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Customer_PowerOfAttorneyDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Customer_Iik = table.Column<string>(type: "character varying(34)", maxLength: 34, nullable: false),
                    Customer_Bik = table.Column<string>(type: "character varying(11)", maxLength: 11, nullable: false),
                    Customer_BankName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Customer_Phone = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Customer_Email = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ContractDate = table.Column<DateOnly>(type: "date", nullable: true),
                    FileSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    FileStoragePath = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    FileSizeBytes = table.Column<long>(type: "bigint", nullable: true),
                    SignedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastReturnReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Contracts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Contracts_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ContractSignatures",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContractId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContractVersion = table.Column<int>(type: "integer", nullable: false),
                    Party = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    SignerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    SignerName = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    SignerIin = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    OrganizationName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    OrganizationBin = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: true),
                    CertificateSerial = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CertificateIssuer = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    CertificateNotBefore = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CertificateNotAfter = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    KeyAlgorithm = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    SignedSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CmsBase64 = table.Column<string>(type: "text", nullable: false),
                    SignedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractSignatures", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ContractSignatures_Contracts_ContractId",
                        column: x => x.ContractId,
                        principalTable: "Contracts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Contracts_ProjectId",
                table: "Contracts",
                column: "ProjectId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ContractSignatures_ContractId_Party",
                table: "ContractSignatures",
                columns: new[] { "ContractId", "Party" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ContractSignatures");

            migrationBuilder.DropTable(
                name: "Contracts");
        }
    }
}
