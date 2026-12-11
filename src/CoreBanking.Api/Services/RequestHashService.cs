using System.Security.Cryptography;
using System.Text;

namespace CoreBanking.Api.Services;

public sealed class RequestHashService
{
    /// <summary>
    /// Hashes a canonical business-request representation. The representation
    /// must exclude authentication tokens and other secrets.
    /// </summary>
    public string ComputeHash(string canonicalRequest)
    {
        ArgumentNullException.ThrowIfNull(canonicalRequest);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest));
        return Convert.ToHexString(hash);
    }
}
