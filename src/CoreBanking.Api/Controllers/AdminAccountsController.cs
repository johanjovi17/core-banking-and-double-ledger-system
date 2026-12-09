using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Controllers;

[ApiController]
[Route("api/admin/accounts")]
[Authorize(Roles = nameof(UserRole.Admin))]
public sealed class AdminAccountsController : ControllerBase
{
    private readonly AccountStatusService _accountStatusService;

    public AdminAccountsController(AccountStatusService accountStatusService)
    {
        _accountStatusService = accountStatusService;
    }

    [HttpPost("{id:guid}/freeze")]
    public Task<ActionResult<AccountResponseDto>> Freeze(
        Guid id,
        CancellationToken cancellationToken) =>
        SetStatusAsync(id, AccountStatus.Frozen, cancellationToken);

    [HttpPost("{id:guid}/unfreeze")]
    public Task<ActionResult<AccountResponseDto>> Unfreeze(
        Guid id,
        CancellationToken cancellationToken) =>
        SetStatusAsync(id, AccountStatus.Active, cancellationToken);

    private async Task<ActionResult<AccountResponseDto>> SetStatusAsync(
        Guid accountId,
        AccountStatus status,
        CancellationToken cancellationToken)
    {
        try
        {
            var account = await _accountStatusService.SetStatusAsync(
                accountId,
                status,
                cancellationToken);
            return account is null ? NotFound() : Ok(account);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The account was updated by another request. Reload it and try again.");
        }
    }
}
