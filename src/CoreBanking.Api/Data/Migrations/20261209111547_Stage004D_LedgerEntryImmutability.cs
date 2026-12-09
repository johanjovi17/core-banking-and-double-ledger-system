using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreBanking.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Stage004D_LedgerEntryImmutability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE FUNCTION public.prevent_ledger_entry_mutation()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                BEGIN
                    RAISE EXCEPTION 'Ledger entries are immutable and cannot be updated or deleted.'
                        USING ERRCODE = '55000';
                END;
                $$;

                CREATE TRIGGER "TR_LedgerEntries_Immutable"
                BEFORE UPDATE OR DELETE
                ON public."LedgerEntries"
                FOR EACH ROW
                EXECUTE FUNCTION public.prevent_ledger_entry_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS "TR_LedgerEntries_Immutable"
                ON public."LedgerEntries";

                DROP FUNCTION IF EXISTS public.prevent_ledger_entry_mutation();
                """);
        }
    }
}
