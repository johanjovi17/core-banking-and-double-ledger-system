using CoreBanking.Api.DTOs;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace CoreBanking.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private const string RefreshTokenCookieName = "refreshToken";
    private const string RefreshTokenCookiePath = "/api/auth";

    private readonly UserRegistrationService _registrationService;
    private readonly AuthenticationService _authenticationService;
    private readonly RefreshTokenService _refreshTokenService;
    private readonly RefreshTokenCookieSettings _cookieSettings;

    public AuthController(
        UserRegistrationService registrationService,
        AuthenticationService authenticationService,
        RefreshTokenService refreshTokenService,
        RefreshTokenCookieSettings cookieSettings)
    {
        _registrationService = registrationService;
        _authenticationService = authenticationService;
        _refreshTokenService = refreshTokenService;
        _cookieSettings = cookieSettings;
    }

    [HttpPost("register")]
    public async Task<ActionResult<RegisterUserResponse>> Register(
        RegisterUserRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _registrationService.RegisterAsync(request, cancellationToken);
        if (response is null)
        {
            return Conflict(new { message = "An account with this email already exists." });
        }

        return StatusCode(StatusCodes.Status201Created, response);
    }

    [HttpPost("login")]
    public async Task<ActionResult<LoginResponseDto>> Login(
        LoginRequestDto request,
        CancellationToken cancellationToken)
    {
        var response = await _authenticationService.LoginAsync(request, cancellationToken);
        if (response is null)
        {
            return Unauthorized(new { message = "Invalid email or password." });
        }

        SetRefreshTokenCookie(response);
        return Ok(response.Response);
    }

    [HttpPost("refresh")]
    public async Task<ActionResult<LoginResponseDto>> Refresh(CancellationToken cancellationToken)
    {
        if (!Request.Cookies.TryGetValue(RefreshTokenCookieName, out var refreshToken)
            || string.IsNullOrWhiteSpace(refreshToken))
        {
            return Unauthorized();
        }

        var response = await _authenticationService.RefreshAsync(refreshToken, cancellationToken);
        if (response is null)
        {
            return Unauthorized();
        }

        SetRefreshTokenCookie(response);
        return Ok(response.Response);
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        if (Request.Cookies.TryGetValue(RefreshTokenCookieName, out var refreshToken)
            && !string.IsNullOrWhiteSpace(refreshToken))
        {
            await _refreshTokenService.RevokeAsync(refreshToken, cancellationToken);
        }

        Response.Cookies.Delete(RefreshTokenCookieName, CreateCookieOptions());
        return NoContent();
    }

    private void SetRefreshTokenCookie(AuthenticationResult result)
    {
        var options = CreateCookieOptions();
        options.Expires = result.RefreshTokenExpiresAt;
        Response.Cookies.Append(RefreshTokenCookieName, result.RefreshToken, options);
    }

    private CookieOptions CreateCookieOptions() => new()
    {
        HttpOnly = true,
        Secure = _cookieSettings.Secure,
        SameSite = SameSiteMode.Strict,
        Path = RefreshTokenCookiePath
    };
}
