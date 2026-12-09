namespace CoreBanking.Api.Services;

public enum WithdrawalError
{
    InvalidAmount,
    AccountNotFound,
    AccountNotActive,
    InsufficientCustomerBalance,
    CashLedgerAccountUnavailable,
    InsufficientCashBalance
}

public sealed class WithdrawalException : Exception
{
    public WithdrawalException(WithdrawalError error)
        : base(error switch
        {
            WithdrawalError.InvalidAmount => "The withdrawal amount must be greater than zero.",
            WithdrawalError.AccountNotFound => "The account was not found.",
            WithdrawalError.AccountNotActive => "Withdrawals are not allowed for this account.",
            WithdrawalError.InsufficientCustomerBalance =>
                "The customer account has insufficient balance.",
            WithdrawalError.CashLedgerAccountUnavailable =>
                "The cash ledger account is not configured for withdrawals.",
            WithdrawalError.InsufficientCashBalance =>
                "The cash ledger account has insufficient balance.",
            _ => "The withdrawal could not be processed."
        })
    {
        Error = error;
    }

    public WithdrawalError Error { get; }
}
