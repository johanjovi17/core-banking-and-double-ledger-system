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
    private readonly AccountRetrievalService _accountRetrievalService;

    public AdminAccountsController(
        AccountStatusService accountStatusService,
        AccountRetrievalService accountRetrievalService)
    {
        _accountStatusService = accountStatusService;
        _accountRetrievalService = accountRetrievalService;
    }

    [HttpGet]
    public async Task<ActionResult<AdminAccountListResponseDto>> GetAccounts(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (page < 1
            || pageSize is < 1 or > 100
            || (long)(page - 1) * pageSize > int.MaxValue)
        {
            return BadRequest(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Page must be positive and pageSize must be between 1 and 100."
            });
        }

        var accounts = await _accountRetrievalService.GetAllForAdminAsync(
            page,
            pageSize,
            cancellationToken);
        return Ok(accounts);
    }

    [HttpGet("summary")]
    public async Task<ActionResult<AdminAccountSummaryDto>> GetSummary(
        CancellationToken cancellationToken = default)
    {
        var summary = await _accountRetrievalService.GetAdminSummaryAsync(cancellationToken);
        return Ok(summary);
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
