using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoreBanking.Api.Tests;

[ApiController]
[Route("test/protected")]
[Authorize]
public sealed class ProtectedTestController : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        return Ok(new
        {
            subject = User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value,
            email = User.FindFirst(JwtRegisteredClaimNames.Email)?.Value,
            role = User.FindFirst("role")?.Value,
            jti = User.FindFirst(JwtRegisteredClaimNames.Jti)?.Value,
            isCustomer = User.IsInRole("Customer")
        });
    }
}
