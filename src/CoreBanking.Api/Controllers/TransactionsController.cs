using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoreBanking.Api.Controllers;

[ApiController]
[Route("api/transactions")]
[Authorize(Roles = nameof(UserRole.Customer))]
public sealed class TransactionsController : ControllerBase
{
    private readonly TransactionHistoryService _transactionHistoryService;

    public TransactionsController(TransactionHistoryService transactionHistoryService)
    {
        _transactionHistoryService = transactionHistoryService;
    }

    [HttpGet]
    public async Task<ActionResult<TransactionHistoryResponseDto>> GetHistory(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] Guid? accountId = null,
        [FromQuery] string? type = null,
        [FromQuery] string? status = null,
        [FromQuery] string? fromDate = null,
        [FromQuery] string? toDate = null,
        CancellationToken cancellationToken = default)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var customerId))
        {
            return Unauthorized();
        }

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

        TransactionType? transactionType = null;
        if (type is not null)
        {
            if (!TryParseDefinedEnum(type, out TransactionType parsedType))
            {
                return InvalidFilter("type must be Deposit, Withdrawal, or Transfer.");
            }

            transactionType = parsedType;
        }

        TransactionStatus? transactionStatus = null;
        if (status is not null)
        {
            if (!TryParseDefinedEnum(status, out TransactionStatus parsedStatus))
            {
                return InvalidFilter("status must be Pending, Completed, or Failed.");
            }

            transactionStatus = parsedStatus;
        }

        DateOnly? parsedFromDate = null;
        if (fromDate is not null)
        {
            if (!DateOnly.TryParseExact(
                    fromDate,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date))
            {
                return InvalidFilter("fromDate must use the yyyy-MM-dd format.");
            }

            parsedFromDate = date;
        }

        DateOnly? parsedToDate = null;
        if (toDate is not null)
        {
            if (!DateOnly.TryParseExact(
                    toDate,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date))
            {
                return InvalidFilter("toDate must use the yyyy-MM-dd format.");
            }

            parsedToDate = date;
        }

        if (parsedFromDate > parsedToDate)
        {
            return InvalidFilter("fromDate must be on or before toDate.");
        }

        DateTimeOffset? fromDateUtc = parsedFromDate is { } startDate
            ? StartOfUtcDay(startDate)
            : null;
        DateTimeOffset? toDateExclusiveUtc = parsedToDate is { } endDate
            && endDate < DateOnly.MaxValue
            ? StartOfUtcDay(endDate.AddDays(1))
            : null;

        var history = await _transactionHistoryService.GetForCustomerAsync(
            customerId,
            page,
            pageSize,
            accountId,
            transactionType,
            transactionStatus,
            fromDateUtc,
            toDateExclusiveUtc,
            cancellationToken);
        return Ok(history);
    }

    [HttpGet("{transactionId:guid}")]
    public async Task<ActionResult<TransactionHistoryItemDto>> GetTransaction(
        Guid transactionId,
        CancellationToken cancellationToken = default)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var customerId))
        {
            return Unauthorized();
        }

        var transaction = await _transactionHistoryService.GetForCustomerByIdAsync(
            customerId,
            transactionId,
            cancellationToken);
        return transaction is null ? NotFound() : Ok(transaction);
    }

    private BadRequestObjectResult InvalidFilter(string title) =>
        BadRequest(new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Title = title
        });

    private static bool TryParseDefinedEnum<TEnum>(string value, out TEnum result)
        where TEnum : struct, Enum
    {
        if (Enum.TryParse(value, ignoreCase: true, out result)
            && Enum.IsDefined(result))
        {
            return true;
        }

        result = default;
        return false;
    }

    private static DateTimeOffset StartOfUtcDay(DateOnly date) =>
        new(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
}
