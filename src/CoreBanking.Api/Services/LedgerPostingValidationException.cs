namespace CoreBanking.Api.Services;

public sealed class LedgerPostingValidationException : Exception
{
    public LedgerPostingValidationException(string message)
        : base(message)
    {
    }
}
