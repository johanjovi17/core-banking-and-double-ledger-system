using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoreBanking.Api.Controllers;

[ApiController]
[Route("api/admin/transactions")]
[Authorize(Roles = nameof(UserRole.Admin))]
public sealed class AdminTransactionsController : ControllerBase
{
    private readonly AdminTransactionService _adminTransactionService;

    public AdminTransactionsController(AdminTransactionService adminTransactionService)
    {
        _adminTransactionService = adminTransactionService;
    }

    [HttpGet]
    public async Task<ActionResult<AdminTransactionListResponseDto>> GetTransactions(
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

        var transactions = await _adminTransactionService.GetTransactionsAsync(
            page,
            pageSize,
            cancellationToken);
        return Ok(transactions);
    }

    [HttpGet("{transactionId:guid}")]
    public async Task<ActionResult<AdminTransactionDetailsDto>> GetTransaction(
        Guid transactionId,
        CancellationToken cancellationToken)
    {
        var transaction = await _adminTransactionService.GetTransactionAsync(
            transactionId,
            cancellationToken);
        return transaction is null ? NotFound() : Ok(transaction);
    }
}
