namespace CoreBanking.Api.Services;

public enum DepositError
{
    InvalidAmount,
    AccountNotFound,
    AccountNotActive,
    CashLedgerAccountUnavailable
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
            _ => "The deposit could not be processed."
        })
    {
        Error = error;
    }

    public DepositError Error { get; }
}
