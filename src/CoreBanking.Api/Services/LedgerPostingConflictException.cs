namespace CoreBanking.Api.Services;

public sealed class LedgerPostingConflictException : Exception
{
    public LedgerPostingConflictException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
