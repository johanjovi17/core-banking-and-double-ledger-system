using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreBanking.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Stage008A_IdempotencyFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IdempotencyRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    RequestHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ResponseStatusCode = table.Column<int>(type: "integer", nullable: true),
                    ResponseBody = table.Column<string>(type: "character varying(32768)", maxLength: 32768, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdempotencyRecords", x => x.Id);
                    table.CheckConstraint("CK_IdempotencyRecords_IdempotencyKey", "\"IdempotencyKey\" ~ '[^[:space:]]'");
                    table.CheckConstraint("CK_IdempotencyRecords_ResponseState", "(\"Status\" = 0 AND \"ResponseStatusCode\" IS NULL AND \"ResponseBody\" IS NULL)\nOR (\"Status\" = 1 AND \"ResponseStatusCode\" IS NOT NULL AND \"ResponseBody\" IS NOT NULL)");
                    table.CheckConstraint("CK_IdempotencyRecords_ResponseStatusCode", "\"ResponseStatusCode\" IS NULL\nOR (\"ResponseStatusCode\" >= 100 AND \"ResponseStatusCode\" <= 599)");
                    table.CheckConstraint("CK_IdempotencyRecords_Status", "\"Status\" IN (0, 1)");
                    table.ForeignKey(
                        name: "FK_IdempotencyRecords_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_IdempotencyRecords_UserId_IdempotencyKey",
                table: "IdempotencyRecords",
                columns: new[] { "UserId", "IdempotencyKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IdempotencyRecords");
        }
    }
}
