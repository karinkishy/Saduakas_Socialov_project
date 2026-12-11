using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Expertise.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ConclusionSigning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Signatures_ConclusionId",
                table: "Signatures");

            migrationBuilder.AlterColumn<string>(
                name: "SignedSha256",
                table: "Signatures",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<string>(
                name: "KeyThumbprint",
                table: "Signatures",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "SignerName",
                table: "Signatures",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "SignerRole",
                table: "Signatures",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ContentSnapshot",
                table: "Conclusions",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "UserSigningKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublicKeyPem = table.Column<string>(type: "text", nullable: false),
                    ProtectedPrivateKey = table.Column<string>(type: "text", nullable: false),
                    Thumbprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IssuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ValidTo = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IsRevoked = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserSigningKeys", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Signatures_ConclusionId_SignerUserId",
                table: "Signatures",
                columns: new[] { "ConclusionId", "SignerUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserSigningKeys_UserId",
                table: "UserSigningKeys",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserSigningKeys");

            migrationBuilder.DropIndex(
                name: "IX_Signatures_ConclusionId_SignerUserId",
                table: "Signatures");

            migrationBuilder.DropColumn(
                name: "KeyThumbprint",
                table: "Signatures");

            migrationBuilder.DropColumn(
                name: "SignerName",
                table: "Signatures");

            migrationBuilder.DropColumn(
                name: "SignerRole",
                table: "Signatures");

            migrationBuilder.DropColumn(
                name: "ContentSnapshot",
                table: "Conclusions");

            migrationBuilder.AlterColumn<string>(
                name: "SignedSha256",
                table: "Signatures",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character(64)",
                oldFixedLength: true,
                oldMaxLength: 64);

            migrationBuilder.CreateIndex(
                name: "IX_Signatures_ConclusionId",
                table: "Signatures",
                column: "ConclusionId");
        }
    }
}
