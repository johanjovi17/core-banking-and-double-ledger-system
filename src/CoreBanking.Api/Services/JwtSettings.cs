using System.Globalization;

namespace CoreBanking.Api.Services;

public sealed class JwtSettings
{
    private JwtSettings(
        string issuer,
        string audience,
        byte[] signingKey,
        int accessTokenExpirationMinutes)
    {
        Issuer = issuer;
        Audience = audience;
        SigningKey = signingKey;
        AccessTokenExpirationMinutes = accessTokenExpirationMinutes;
    }

    public string Issuer { get; }

    public string Audience { get; }

    public byte[] SigningKey { get; }

    public int AccessTokenExpirationMinutes { get; }

    public static JwtSettings Load(IConfiguration configuration)
    {
        var issuer = configuration["Jwt:Issuer"];
        if (string.IsNullOrWhiteSpace(issuer))
        {
            throw new InvalidOperationException("JWT issuer is missing. Configure Jwt:Issuer.");
        }

        var audience = configuration["Jwt:Audience"];
        if (string.IsNullOrWhiteSpace(audience))
        {
            throw new InvalidOperationException("JWT audience is missing. Configure Jwt:Audience.");
        }

        var signingKeyValue = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(signingKeyValue))
        {
            throw new InvalidOperationException(
                "JWT signing key is missing. Configure Jwt:SigningKey using development user secrets or a secure environment variable.");
        }

        byte[] signingKey;
        try
        {
            signingKey = Convert.FromBase64String(signingKeyValue);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "JWT signing key must be Base64-encoded random key material of at least 256 bits.",
                exception);
        }

        if (signingKey.Length < 32)
        {
            throw new InvalidOperationException(
                "JWT signing key must contain at least 256 bits of key material.");
        }

        if (!int.TryParse(
                configuration["Jwt:AccessTokenExpirationMinutes"],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var expirationMinutes)
            || expirationMinutes <= 0)
        {
            throw new InvalidOperationException(
                "JWT access-token expiration must be a positive number of minutes. Configure Jwt:AccessTokenExpirationMinutes.");
        }

        return new JwtSettings(issuer, audience, signingKey, expirationMinutes);
    }
}
