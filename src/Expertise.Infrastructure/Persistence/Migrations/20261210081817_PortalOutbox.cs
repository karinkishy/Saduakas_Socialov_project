using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Expertise.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PortalOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AttemptLimit",
                table: "PortalMessages",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "ConclusionId",
                table: "PortalMessages",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PortalAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PortalMessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    RequestAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ResponseAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Success = table.Column<bool>(type: "boolean", nullable: false),
                    Receipt = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PortalAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PortalAttempts_PortalMessages_PortalMessageId",
                        column: x => x.PortalMessageId,
                        principalTable: "PortalMessages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PortalMessages_ExpertCaseId",
                table: "PortalMessages",
                column: "ExpertCaseId");

            migrationBuilder.CreateIndex(
                name: "IX_PortalAttempts_PortalMessageId",
                table: "PortalAttempts",
                column: "PortalMessageId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PortalAttempts");

            migrationBuilder.DropIndex(
                name: "IX_PortalMessages_ExpertCaseId",
                table: "PortalMessages");

            migrationBuilder.DropColumn(
                name: "AttemptLimit",
                table: "PortalMessages");

            migrationBuilder.DropColumn(
                name: "ConclusionId",
                table: "PortalMessages");
        }
    }
}
