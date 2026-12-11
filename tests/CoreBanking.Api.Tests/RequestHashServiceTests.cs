using CoreBanking.Api.Services;

namespace CoreBanking.Api.Tests;

public sealed class RequestHashServiceTests
{
    [Fact]
    public void Same_canonical_request_produces_the_same_sha256_hash()
    {
        var service = new RequestHashService();
        const string canonicalRequest = "transfer|source-1|destination-2|300|INR";

        Assert.Equal(
            service.ComputeHash(canonicalRequest),
            service.ComputeHash(canonicalRequest));
    }

    [Fact]
    public void Different_canonical_requests_produce_different_hashes()
    {
        var service = new RequestHashService();

        Assert.NotEqual(
            service.ComputeHash("transfer|source-1|destination-2|300|INR"),
            service.ComputeHash("transfer|source-1|destination-2|301|INR"));
    }

    [Fact]
    public void Hash_is_64_hexadecimal_characters()
    {
        var hash = new RequestHashService().ComputeHash("canonical-request");

        Assert.Equal(64, hash.Length);
        Assert.All(hash, character => Assert.True(char.IsAsciiHexDigit(character)));
    }
}
