namespace CoreBanking.Api.Services;

public enum DepositError
{
    InvalidAmount,
    AccountNotFound,
    AccountNotActive,
    CashLedgerAccountUnavailable,
    IdempotencyConflict,
    IdempotencyInProgress
}

public sealed class DepositException : Exception
{
    public DepositException(DepositError error)
        : base(error switch
        {
            DepositError.InvalidAmount => "The deposit amount must be greater than zero.",
            DepositError.AccountNotFound => "The account was not found.",
            DepositError.AccountNotActive => "Deposits are not allowed for this account.",
            DepositError.CashLedgerAccountUnavailable =>
                "The cash ledger account is not configured for deposits.",
            DepositError.IdempotencyConflict =>
                "The idempotency key was already used with a different deposit request.",
            DepositError.IdempotencyInProgress =>
                "A deposit with this idempotency key is already in progress.",
            _ => "The deposit could not be processed."
        })
    {
        Error = error;
    }

    public DepositError Error { get; }
}
