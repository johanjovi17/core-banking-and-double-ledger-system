using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreBanking.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddInternalLedgerAccountsAndPosting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LedgerEntries_TransactionId",
                table: "LedgerEntries");

            migrationBuilder.AlterColumn<Guid>(
                name: "AccountId",
                table: "LedgerEntries",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<bool>(
                name: "IsPostingAnchor",
                table: "LedgerEntries",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "LedgerAccountId",
                table: "LedgerEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LedgerAccounts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    AccountType = table.Column<int>(type: "integer", nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Balance = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LedgerAccounts", x => x.Id);
                    table.CheckConstraint("CK_LedgerAccounts_Currency", "char_length(\"Currency\") = 3");
                });

            migrationBuilder.CreateIndex(
                name: "IX_LedgerEntries_LedgerAccountId",
                table: "LedgerEntries",
                column: "LedgerAccountId");

            migrationBuilder.CreateIndex(
                name: "UX_LedgerEntries_PostingAnchor_TransactionId",
                table: "LedgerEntries",
                column: "TransactionId",
                unique: true,
                filter: "\"IsPostingAnchor\" = TRUE");

            migrationBuilder.AddCheckConstraint(
                name: "CK_LedgerEntries_ExactlyOneAccount",
                table: "LedgerEntries",
                sql: "(\"AccountId\" IS NOT NULL AND \"LedgerAccountId\" IS NULL)\nOR (\"AccountId\" IS NULL AND \"LedgerAccountId\" IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_LedgerAccounts_Code",
                table: "LedgerAccounts",
                column: "Code",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_LedgerEntries_LedgerAccounts_LedgerAccountId",
                table: "LedgerEntries",
                column: "LedgerAccountId",
                principalTable: "LedgerAccounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LedgerEntries_LedgerAccounts_LedgerAccountId",
                table: "LedgerEntries");

            migrationBuilder.DropTable(
                name: "LedgerAccounts");

            migrationBuilder.DropIndex(
                name: "IX_LedgerEntries_LedgerAccountId",
                table: "LedgerEntries");

            migrationBuilder.DropIndex(
                name: "UX_LedgerEntries_PostingAnchor_TransactionId",
                table: "LedgerEntries");

            migrationBuilder.DropCheckConstraint(
                name: "CK_LedgerEntries_ExactlyOneAccount",
                table: "LedgerEntries");

            migrationBuilder.DropColumn(
                name: "IsPostingAnchor",
                table: "LedgerEntries");

            migrationBuilder.DropColumn(
                name: "LedgerAccountId",
                table: "LedgerEntries");

            migrationBuilder.AlterColumn<Guid>(
                name: "AccountId",
                table: "LedgerEntries",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_LedgerEntries_TransactionId",
                table: "LedgerEntries",
                column: "TransactionId");
        }
    }
}
