namespace CoreBanking.Api.Services;

public sealed class RefreshTokenCookieSettings
{
    private RefreshTokenCookieSettings(bool secure)
    {
        Secure = secure;
    }

    public bool Secure { get; }

    public static RefreshTokenCookieSettings Load(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var configuredValue = configuration["RefreshTokens:Cookie:Secure"];
        if (configuredValue is null)
        {
            return new RefreshTokenCookieSettings(!environment.IsDevelopment());
        }

        if (!bool.TryParse(configuredValue, out var secure))
        {
            throw new InvalidOperationException(
                "RefreshTokens:Cookie:Secure must be true or false.");
        }

        return new RefreshTokenCookieSettings(secure);
    }
}
