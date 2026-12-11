namespace CoreBanking.Api.Services;

public sealed class IdempotencyValidationException : ArgumentException
{
    public IdempotencyValidationException(string message, string parameterName)
        : base(message, parameterName)
    {
    }
}
