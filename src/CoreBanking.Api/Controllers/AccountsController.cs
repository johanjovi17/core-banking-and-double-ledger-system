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
    private readonly TransferService _transferService;

    public AccountsController(
        AccountCreationService accountCreationService,
        AccountRetrievalService accountRetrievalService,
        DepositService depositService,
        WithdrawalService withdrawalService,
        TransferService transferService)
    {
        _accountCreationService = accountCreationService;
        _accountRetrievalService = accountRetrievalService;
        _depositService = depositService;
        _withdrawalService = withdrawalService;
        _transferService = transferService;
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
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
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
                idempotencyKey,
                request,
                cancellationToken);
            return new ContentResult
            {
                StatusCode = deposit.StatusCode,
                ContentType = "application/json; charset=utf-8",
                Content = deposit.ResponseBody
            };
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
                DepositError.IdempotencyConflict
                    or DepositError.IdempotencyInProgress => Conflict(new ProblemDetails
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
        catch (IdempotencyValidationException exception)
        {
            return BadRequest(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = exception.Message
            });
        }
        catch (IdempotencyClaimRetryRequiredException)
        {
            return Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The deposit could not be safely claimed. Retry the request.");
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
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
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
                idempotencyKey,
                request,
                cancellationToken);
            return new ContentResult
            {
                StatusCode = withdrawal.StatusCode,
                ContentType = "application/json; charset=utf-8",
                Content = withdrawal.ResponseBody
            };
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
                    or WithdrawalError.InsufficientCashBalance
                    or WithdrawalError.IdempotencyConflict
                    or WithdrawalError.IdempotencyInProgress => Conflict(new ProblemDetails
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
        catch (IdempotencyValidationException exception)
        {
            return BadRequest(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = exception.Message
            });
        }
        catch (IdempotencyClaimRetryRequiredException)
        {
            return Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The withdrawal could not be safely claimed. Retry the request.");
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

    [HttpPost("{sourceAccountId:guid}/transfers")]
    public async Task<ActionResult<TransferResponseDto>> Transfer(
        Guid sourceAccountId,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        TransferRequestDto request,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
        {
            return Unauthorized();
        }

        try
        {
            var transfer = await _transferService.TransferAsync(
                userId,
                sourceAccountId,
                idempotencyKey,
                request,
                cancellationToken);
            return new ContentResult
            {
                StatusCode = transfer.StatusCode,
                ContentType = "application/json; charset=utf-8",
                Content = transfer.ResponseBody
            };
        }
        catch (TransferException exception)
        {
            return exception.Error switch
            {
                TransferError.InvalidAmount
                    or TransferError.InvalidDestinationAccountId
                    or TransferError.SameAccount => BadRequest(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = exception.Message
                }),
                TransferError.SourceAccountNotFound
                    or TransferError.DestinationAccountNotFound => NotFound(),
                TransferError.AccountNotActive
                    or TransferError.CurrencyMismatch
                    or TransferError.InsufficientBalance
                    or TransferError.IdempotencyConflict
                    or TransferError.IdempotencyInProgress => Conflict(new ProblemDetails
                {
                    Status = StatusCodes.Status409Conflict,
                    Title = exception.Message
                }),
                _ => Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Unable to process the transfer at this time.")
            };
        }
        catch (IdempotencyValidationException exception)
        {
            return BadRequest(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = exception.Message
            });
        }
        catch (IdempotencyClaimRetryRequiredException)
        {
            return Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The transfer could not be safely claimed. Retry the request.");
        }
        catch (LedgerPostingConflictException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "An account changed during the transfer. Please retry."
            });
        }
        catch (LedgerPostingValidationException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "The transfer could not be posted."
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "An account changed during the transfer. Please retry."
            });
        }
    }
}
