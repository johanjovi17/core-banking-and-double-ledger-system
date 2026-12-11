namespace CoreBanking.Api.Services;

public enum TransferError
{
    InvalidAmount,
    InvalidDestinationAccountId,
    SourceAccountNotFound,
    DestinationAccountNotFound,
    SameAccount,
    AccountNotActive,
    CurrencyMismatch,
    InsufficientBalance,
    IdempotencyConflict,
    IdempotencyInProgress
}

public sealed class TransferException : Exception
{
    public TransferException(TransferError error)
        : base(error switch
        {
            TransferError.InvalidAmount => "The transfer amount must be greater than zero.",
            TransferError.InvalidDestinationAccountId =>
                "A valid destination account is required.",
            TransferError.SourceAccountNotFound => "The source account was not found.",
            TransferError.DestinationAccountNotFound => "The destination account was not found.",
            TransferError.SameAccount => "Source and destination accounts must be different.",
            TransferError.AccountNotActive => "Transfers require active accounts.",
            TransferError.CurrencyMismatch => "Source and destination currencies must match.",
            TransferError.InsufficientBalance => "The source account has insufficient balance.",
            TransferError.IdempotencyConflict =>
                "The idempotency key was already used for a different transfer request.",
            TransferError.IdempotencyInProgress =>
                "A transfer with this idempotency key is already in progress.",
            _ => "The transfer could not be processed."
        })
    {
        Error = error;
    }

    public TransferError Error { get; }
}
