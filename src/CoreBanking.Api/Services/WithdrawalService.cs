using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CoreBanking.Api.Services;

public sealed class WithdrawalService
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

    public WithdrawalService(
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

    public async Task<WithdrawalServiceResult> WithdrawAsync(
        Guid customerId,
        Guid accountId,
        string? idempotencyKey,
        WithdrawalRequestDto request,
        CancellationToken cancellationToken = default)
    {
        await using var databaseTransaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            var canonicalRequest = JsonSerializer.Serialize(
                new CanonicalWithdrawalRequest(
                    "Withdrawal",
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
                    return new WithdrawalServiceResult(
                        claim.ResponseStatusCode
                            ?? throw new InvalidOperationException(
                                "A replayed withdrawal has no stored response status code."),
                        claim.ResponseBody
                            ?? throw new InvalidOperationException(
                                "A replayed withdrawal has no stored response body."),
                        IsReplay: true);
                case IdempotencyClaimOutcome.Conflict:
                    throw new WithdrawalException(WithdrawalError.IdempotencyConflict);
                case IdempotencyClaimOutcome.InProgress:
                    throw new WithdrawalException(WithdrawalError.IdempotencyInProgress);
                case IdempotencyClaimOutcome.Acquired:
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unknown idempotency outcome: {claim.Outcome}.");
            }

            if (request.Amount <= 0)
            {
                throw new WithdrawalException(WithdrawalError.InvalidAmount);
            }

            var account = await _context.Accounts.SingleOrDefaultAsync(
                candidate => candidate.Id == accountId && candidate.UserId == customerId,
                cancellationToken);
            if (account is null)
            {
                throw new WithdrawalException(WithdrawalError.AccountNotFound);
            }

            if (account.Status != AccountStatus.Active)
            {
                throw new WithdrawalException(WithdrawalError.AccountNotActive);
            }

            if (account.Balance < request.Amount)
            {
                throw new WithdrawalException(WithdrawalError.InsufficientCustomerBalance);
            }

            var cashAccountCode = _configuration[
                $"{CashLedgerAccountCodesConfigurationKey}:{account.Currency}"];
            if (string.IsNullOrWhiteSpace(cashAccountCode))
            {
                throw new WithdrawalException(WithdrawalError.CashLedgerAccountUnavailable);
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
                throw new WithdrawalException(WithdrawalError.CashLedgerAccountUnavailable);
            }

            if (cashAccount.Balance < request.Amount)
            {
                throw new WithdrawalException(WithdrawalError.InsufficientCashBalance);
            }

            var transaction = new Transaction
            {
                Id = Guid.NewGuid(),
                SourceAccountId = account.Id,
                Amount = request.Amount,
                Type = TransactionType.Withdrawal,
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
                        AccountId = account.Id,
                        EntryType = LedgerEntryType.Debit,
                        Amount = request.Amount
                    },
                    new LedgerPostingLine
                    {
                        LedgerAccountId = cashAccount.Id,
                        EntryType = LedgerEntryType.Credit,
                        Amount = request.Amount
                    }
                ],
                cancellationToken);

            var response = new WithdrawalResponseDto
            {
                Id = transaction.Id,
                SourceAccountId = account.Id,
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

            return new WithdrawalServiceResult(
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

    private sealed record CanonicalWithdrawalRequest(
        string Operation,
        Guid AccountId,
        long Amount,
        string? Description);
}
