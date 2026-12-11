using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CoreBanking.Api.Services;

public sealed class DepositService
{
    private const int CreatedStatusCode = StatusCodes.Status201Created;
    private const string CashLedgerAccountCodesConfigurationKey =
        "Deposits:CashLedgerAccountCodes";
    private static readonly JsonSerializerOptions ResponseJsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly ApplicationDbContext _context;
    private readonly LedgerPostingService _ledgerPostingService;
    private readonly IConfiguration _configuration;
    private readonly IdempotencyCoordinator _idempotencyCoordinator;
    private readonly RequestHashService _requestHashService;

    public DepositService(
        ApplicationDbContext context,
        LedgerPostingService ledgerPostingService,
        IConfiguration configuration,
        IdempotencyCoordinator idempotencyCoordinator,
        RequestHashService requestHashService)
    {
        _context = context;
        _ledgerPostingService = ledgerPostingService;
        _configuration = configuration;
        _idempotencyCoordinator = idempotencyCoordinator;
        _requestHashService = requestHashService;
    }

    public async Task<DepositServiceResult> DepositAsync(
        Guid customerId,
        Guid accountId,
        string? idempotencyKey,
        DepositRequestDto request,
        CancellationToken cancellationToken = default)
    {
        await using var databaseTransaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            var canonicalRequest = JsonSerializer.Serialize(
                new CanonicalDepositRequest(
                    "Deposit",
                    accountId,
                    request.Amount,
                    request.Description));
            var requestHash = _requestHashService.ComputeHash(canonicalRequest);
            var claim = await _idempotencyCoordinator.ClaimAsync(
                customerId,
                idempotencyKey,
                requestHash,
                cancellationToken);

            switch (claim.Outcome)
            {
                case IdempotencyClaimOutcome.Replay:
                    await databaseTransaction.RollbackAsync(CancellationToken.None);
                    return new DepositServiceResult(
                        claim.ResponseStatusCode
                            ?? throw new InvalidOperationException(
                                "A replayed deposit has no stored response status code."),
                        claim.ResponseBody
                            ?? throw new InvalidOperationException(
                                "A replayed deposit has no stored response body."),
                        IsReplay: true);
                case IdempotencyClaimOutcome.Conflict:
                    throw new DepositException(DepositError.IdempotencyConflict);
                case IdempotencyClaimOutcome.InProgress:
                    throw new DepositException(DepositError.IdempotencyInProgress);
                case IdempotencyClaimOutcome.Acquired:
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unknown idempotency outcome: {claim.Outcome}.");
            }

            if (request.Amount <= 0)
            {
                throw new DepositException(DepositError.InvalidAmount);
            }

            var account = await _context.Accounts.SingleOrDefaultAsync(
                candidate => candidate.Id == accountId && candidate.UserId == customerId,
                cancellationToken);
            if (account is null)
            {
                throw new DepositException(DepositError.AccountNotFound);
            }

            if (account.Status != AccountStatus.Active)
            {
                throw new DepositException(DepositError.AccountNotActive);
            }

            var cashAccountCode = _configuration[
                $"{CashLedgerAccountCodesConfigurationKey}:{account.Currency}"];
            if (string.IsNullOrWhiteSpace(cashAccountCode))
            {
                throw new DepositException(DepositError.CashLedgerAccountUnavailable);
            }

            var cashAccount = await _context.LedgerAccounts.SingleOrDefaultAsync(
                candidate => candidate.Code == cashAccountCode,
                cancellationToken);
            if (cashAccount is null
                || !cashAccount.IsActive
                || cashAccount.AccountType != LedgerAccountType.Asset
                || !string.Equals(
                    cashAccount.Currency,
                    account.Currency,
                    StringComparison.Ordinal))
            {
                throw new DepositException(DepositError.CashLedgerAccountUnavailable);
            }

            var transaction = new Transaction
            {
                Id = Guid.NewGuid(),
                DestinationAccountId = account.Id,
                Amount = request.Amount,
                Type = TransactionType.Deposit,
                Status = TransactionStatus.Pending,
                Description = request.Description,
                CreatedAt = DateTimeOffset.UtcNow
            };

            _context.Transactions.Add(transaction);
            await _context.SaveChangesAsync(cancellationToken);

            await _ledgerPostingService.PostWithinCurrentTransactionAsync(
                transaction.Id,
                [
                    new LedgerPostingLine
                    {
                        LedgerAccountId = cashAccount.Id,
                        EntryType = LedgerEntryType.Debit,
                        Amount = request.Amount
                    },
                    new LedgerPostingLine
                    {
                        AccountId = account.Id,
                        EntryType = LedgerEntryType.Credit,
                        Amount = request.Amount
                    }
                ],
                cancellationToken);

            var response = new DepositResponseDto
            {
                Id = transaction.Id,
                DestinationAccountId = account.Id,
                Amount = transaction.Amount,
                Currency = account.Currency,
                Type = transaction.Type,
                Status = transaction.Status,
                Description = transaction.Description,
                CreatedAt = transaction.CreatedAt
            };
            var responseBody = JsonSerializer.Serialize(response, ResponseJsonOptions);
            await _idempotencyCoordinator.CompleteAsync(
                claim.Record,
                CreatedStatusCode,
                responseBody,
                cancellationToken);

            await databaseTransaction.CommitAsync(cancellationToken);

            return new DepositServiceResult(
                CreatedStatusCode,
                responseBody,
                IsReplay: false);
        }
        catch
        {
            await databaseTransaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private sealed record CanonicalDepositRequest(
        string Operation,
        Guid AccountId,
        long Amount,
        string? Description);
}
