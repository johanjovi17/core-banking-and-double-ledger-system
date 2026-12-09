using System.Security.Cryptography;

namespace CoreBanking.Api.Services;

public sealed class AccountNumberGenerator : IAccountNumberGenerator
{
    public string Generate()
    {
        var digits = new char[12];
        for (var index = 0; index < digits.Length; index++)
        {
            digits[index] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }

        return new string(digits);
    }
}
