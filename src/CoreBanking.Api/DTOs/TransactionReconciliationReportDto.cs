namespace CoreBanking.Api.DTOs;

public sealed class TransactionReconciliationReportDto
{
    public DateTimeOffset ReconciliationTimestampUtc { get; init; }

    public int TransactionsChecked { get; init; }

    public int TransactionsWithAnomalies { get; init; }

    public int TotalAnomalyCount { get; init; }

    public IReadOnlyList<TransactionReconciliationAnomalyDto> Anomalies { get; init; } = [];
}
