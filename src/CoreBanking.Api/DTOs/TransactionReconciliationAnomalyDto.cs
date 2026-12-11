using CoreBanking.Api.Models;

namespace CoreBanking.Api.DTOs;

public sealed class TransactionReconciliationAnomalyDto
{
    public Guid TransactionId { get; init; }

    public TransactionType TransactionType { get; init; }

    public TransactionStatus TransactionStatus { get; init; }

    public string AnomalyCategory { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public long DebitTotal { get; init; }

    public long CreditTotal { get; init; }

    public long DebitCreditDifference { get; init; }

    public long? ExpectedTransactionAmount { get; init; }
}
