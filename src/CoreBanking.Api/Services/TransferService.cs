using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class TransferService
{
    private const int CreatedStatusCode = StatusCodes.Status201Created;
    private static readonly JsonSerializerOptions ResponseJsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly ApplicationDbContext _context;
    private readonly LedgerPostingService _ledgerPostingService;
    private readonly IdempotencyCoordinator _idempotencyCoordinator;
    private readonly RequestHashService _requestHashService;

    public TransferService(
        ApplicationDbContext context,
        LedgerPostingService ledgerPostingService,
        IdempotencyCoordinator idempotencyCoordinator,
        RequestHashService requestHashService)
    {
        _context = context;
        _ledgerPostingService = ledgerPostingService;
        _idempotencyCoordinator = idempotencyCoordinator;
        _requestHashService = requestHashService;
    }

    public async Task<TransferServiceResult> TransferAsync(
        Guid customerId,
        Guid sourceAccountId,
        string? idempotencyKey,
        TransferRequestDto request,
        CancellationToken cancellationToken = default)
    {
        await using var databaseTransaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            var canonicalRequest = JsonSerializer.Serialize(
                new CanonicalTransferRequest(
                    "Transfer",
                    sourceAccountId,
                    request.DestinationAccountId,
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
                    return new TransferServiceResult(
                        claim.ResponseStatusCode
                            ?? throw new InvalidOperationException(
                                "A replayed transfer has no stored response status code."),
                        claim.ResponseBody
                            ?? throw new InvalidOperationException(
                                "A replayed transfer has no stored response body."),
                        IsReplay: true);
                case IdempotencyClaimOutcome.Conflict:
                    throw new TransferException(TransferError.IdempotencyConflict);
                case IdempotencyClaimOutcome.InProgress:
                    throw new TransferException(TransferError.IdempotencyInProgress);
                case IdempotencyClaimOutcome.Acquired:
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unknown idempotency outcome: {claim.Outcome}.");
            }

            if (request.Amount <= 0)
            {
                throw new TransferException(TransferError.InvalidAmount);
            }

            if (request.DestinationAccountId is not Guid destinationAccountId
                || destinationAccountId == Guid.Empty)
            {
                throw new TransferException(TransferError.InvalidDestinationAccountId);
            }

            var sourceAccount = await _context.Accounts.SingleOrDefaultAsync(
                account => account.Id == sourceAccountId && account.UserId == customerId,
                cancellationToken);
            if (sourceAccount is null)
            {
                throw new TransferException(TransferError.SourceAccountNotFound);
            }

            var destinationAccount = await _context.Accounts.SingleOrDefaultAsync(
                account => account.Id == destinationAccountId,
                cancellationToken);
            if (destinationAccount is null)
            {
                throw new TransferException(TransferError.DestinationAccountNotFound);
            }

            if (sourceAccount.Id == destinationAccount.Id)
            {
                throw new TransferException(TransferError.SameAccount);
            }

            if (sourceAccount.Status != AccountStatus.Active
                || destinationAccount.Status != AccountStatus.Active)
            {
                throw new TransferException(TransferError.AccountNotActive);
            }

            if (!string.Equals(
                    sourceAccount.Currency,
                    destinationAccount.Currency,
                    StringComparison.Ordinal))
            {
                throw new TransferException(TransferError.CurrencyMismatch);
            }

            if (sourceAccount.Balance < request.Amount)
            {
                throw new TransferException(TransferError.InsufficientBalance);
            }

            var transaction = new Transaction
            {
                Id = Guid.NewGuid(),
                SourceAccountId = sourceAccount.Id,
                DestinationAccountId = destinationAccount.Id,
                Amount = request.Amount,
                Type = TransactionType.Transfer,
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
                        AccountId = sourceAccount.Id,
                        EntryType = LedgerEntryType.Debit,
                        Amount = request.Amount
                    },
                    new LedgerPostingLine
                    {
                        AccountId = destinationAccount.Id,
                        EntryType = LedgerEntryType.Credit,
                        Amount = request.Amount
                    }
                ],
                cancellationToken);

            var response = new TransferResponseDto
            {
                Id = transaction.Id,
                SourceAccountId = sourceAccount.Id,
                DestinationAccountId = destinationAccount.Id,
                Amount = transaction.Amount,
                Currency = sourceAccount.Currency,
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

            return new TransferServiceResult(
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

    private sealed record CanonicalTransferRequest(
        string Operation,
        Guid SourceAccountId,
        Guid? DestinationAccountId,
        long Amount,
        string? Description);
}
