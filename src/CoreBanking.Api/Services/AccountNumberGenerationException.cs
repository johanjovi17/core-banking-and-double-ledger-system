namespace CoreBanking.Api.Services;

public sealed class AccountNumberGenerationException : Exception
{
    public AccountNumberGenerationException()
        : base("A unique account number could not be generated.")
    {
    }
}
