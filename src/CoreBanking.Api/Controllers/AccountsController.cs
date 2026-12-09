using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoreBanking.Api.Controllers;

[ApiController]
[Route("api/accounts")]
[Authorize(Roles = nameof(UserRole.Customer))]
public sealed class AccountsController : ControllerBase
{
    private readonly AccountCreationService _accountCreationService;

    public AccountsController(AccountCreationService accountCreationService)
    {
        _accountCreationService = accountCreationService;
    }

    [HttpPost]
    public async Task<ActionResult<AccountResponseDto>> Create(
        AccountCreationRequestDto request,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
        {
            return Unauthorized();
        }

        try
        {
            var account = await _accountCreationService.CreateAsync(
                userId,
                request,
                cancellationToken);
            return StatusCode(StatusCodes.Status201Created, account);
        }
        catch (AccountNumberGenerationException)
        {
            return Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "Unable to create an account at this time.");
        }
    }
}
