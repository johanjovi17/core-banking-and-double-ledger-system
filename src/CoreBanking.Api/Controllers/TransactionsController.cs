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

        var history = await _transactionHistoryService.GetForCustomerAsync(
            customerId,
            page,
            pageSize,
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
}
