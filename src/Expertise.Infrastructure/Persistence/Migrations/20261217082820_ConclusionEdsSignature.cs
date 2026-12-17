using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Expertise.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ConclusionEdsSignature : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CertificateIssuer",
                table: "Signatures",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CertificateSerial",
                table: "Signatures",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CmsBase64",
                table: "Signatures",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Method",
                table: "Signatures",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "Training"); // уже поставленные подписи — учебные

            migrationBuilder.AddColumn<string>(
                name: "SignerIin",
                table: "Signatures",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CertificateIssuer",
                table: "Signatures");

            migrationBuilder.DropColumn(
                name: "CertificateSerial",
                table: "Signatures");

            migrationBuilder.DropColumn(
                name: "CmsBase64",
                table: "Signatures");

            migrationBuilder.DropColumn(
                name: "Method",
                table: "Signatures");

            migrationBuilder.DropColumn(
                name: "SignerIin",
                table: "Signatures");
        }
    }
}
