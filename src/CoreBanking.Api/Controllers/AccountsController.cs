using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Controllers;

[ApiController]
[Route("api/accounts")]
[Authorize(Roles = nameof(UserRole.Customer))]
public sealed class AccountsController : ControllerBase
{
    private readonly AccountCreationService _accountCreationService;
    private readonly AccountRetrievalService _accountRetrievalService;
    private readonly DepositService _depositService;
    private readonly WithdrawalService _withdrawalService;

    public AccountsController(
        AccountCreationService accountCreationService,
        AccountRetrievalService accountRetrievalService,
        DepositService depositService,
        WithdrawalService withdrawalService)
    {
        _accountCreationService = accountCreationService;
        _accountRetrievalService = accountRetrievalService;
        _depositService = depositService;
        _withdrawalService = withdrawalService;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AccountResponseDto>>> GetForCurrentCustomer(
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
        {
            return Unauthorized();
        }

        var accounts = await _accountRetrievalService.GetForUserAsync(
            userId,
            cancellationToken);
        return Ok(accounts);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<AccountResponseDto>> GetForCurrentCustomer(
        Guid id,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
        {
            return Unauthorized();
        }

        var account = await _accountRetrievalService.GetForUserAsync(
            id,
            userId,
            cancellationToken);
        return account is null ? NotFound() : Ok(account);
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

    [HttpPost("{accountId:guid}/deposits")]
    public async Task<ActionResult<DepositResponseDto>> Deposit(
        Guid accountId,
        DepositRequestDto request,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
        {
            return Unauthorized();
        }

        try
        {
            var deposit = await _depositService.DepositAsync(
                userId,
                accountId,
                request,
                cancellationToken);
            return StatusCode(StatusCodes.Status201Created, deposit);
        }
        catch (DepositException exception)
        {
            return exception.Error switch
            {
                DepositError.InvalidAmount => BadRequest(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = exception.Message
                }),
                DepositError.AccountNotFound => NotFound(),
                DepositError.AccountNotActive => Conflict(new ProblemDetails
                {
                    Status = StatusCodes.Status409Conflict,
                    Title = exception.Message
                }),
                DepositError.CashLedgerAccountUnavailable => Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Unable to process the deposit at this time."),
                _ => Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Unable to process the deposit at this time.")
            };
        }
        catch (LedgerPostingConflictException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "The account changed during the deposit. Please retry."
            });
        }
        catch (LedgerPostingValidationException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "The deposit could not be posted."
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "The account changed during the deposit. Please retry."
            });
        }
    }

    [HttpPost("{accountId:guid}/withdrawals")]
    public async Task<ActionResult<WithdrawalResponseDto>> Withdraw(
        Guid accountId,
        WithdrawalRequestDto request,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
        {
            return Unauthorized();
        }

        try
        {
            var withdrawal = await _withdrawalService.WithdrawAsync(
                userId,
                accountId,
                request,
                cancellationToken);
            return StatusCode(StatusCodes.Status201Created, withdrawal);
        }
        catch (WithdrawalException exception)
        {
            return exception.Error switch
            {
                WithdrawalError.InvalidAmount => BadRequest(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = exception.Message
                }),
                WithdrawalError.AccountNotFound => NotFound(),
                WithdrawalError.AccountNotActive => Conflict(new ProblemDetails
                {
                    Status = StatusCodes.Status409Conflict,
                    Title = exception.Message
                }),
                WithdrawalError.InsufficientCustomerBalance
                    or WithdrawalError.InsufficientCashBalance => Conflict(new ProblemDetails
                {
                    Status = StatusCodes.Status409Conflict,
                    Title = exception.Message
                }),
                WithdrawalError.CashLedgerAccountUnavailable => Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Unable to process the withdrawal at this time."),
                _ => Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Unable to process the withdrawal at this time.")
            };
        }
        catch (LedgerPostingConflictException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "The account changed during the withdrawal. Please retry."
            });
        }
        catch (LedgerPostingValidationException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "The withdrawal could not be posted."
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "The account changed during the withdrawal. Please retry."
            });
        }
    }
}
