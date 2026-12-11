namespace CoreBanking.Api.DTOs;

public sealed class LedgerReconciliationReportDto
{
    public DateTimeOffset ReconciliationTimestampUtc { get; init; }

    public int CustomerAccountsChecked { get; init; }

    public int InternalLedgerAccountsChecked { get; init; }

    public int TotalAccountsChecked { get; init; }

    public int DiscrepancyCount { get; init; }

    public IReadOnlyList<LedgerBalanceDiscrepancyDto> Discrepancies { get; init; } = [];
}
