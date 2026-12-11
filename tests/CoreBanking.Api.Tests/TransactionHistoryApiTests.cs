using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Tests;

public sealed class TransactionHistoryApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static readonly Guid OtherUserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    private static long _accountNumber = 910000000000;

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public TransactionHistoryApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Customer_sees_deposits_withdrawals_and_transfers_for_either_owned_account()
    {
        var ownSource = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var ownDestination = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var otherSource = CreateAccount(OtherUserId, "INR");
        var otherDestination = CreateAccount(OtherUserId, "INR");
        var otherUsdAccount = CreateAccount(OtherUserId, "USD");

        var deposit = CreateTransaction(
            TransactionType.Deposit,
            null,
            ownSource.Id,
            DateTimeOffset.UtcNow.AddMinutes(-4));
        var withdrawal = CreateTransaction(
            TransactionType.Withdrawal,
            ownSource.Id,
            null,
            DateTimeOffset.UtcNow.AddMinutes(-3));
        var outgoingTransfer = CreateTransaction(
            TransactionType.Transfer,
            ownSource.Id,
            otherDestination.Id,
            DateTimeOffset.UtcNow.AddMinutes(-2));
        var incomingTransfer = CreateTransaction(
            TransactionType.Transfer,
            otherSource.Id,
            ownDestination.Id,
            DateTimeOffset.UtcNow.AddMinutes(-1));
        var otherCustomerDeposit = CreateTransaction(
            TransactionType.Deposit,
            null,
            otherUsdAccount.Id,
            DateTimeOffset.UtcNow);

        await SeedAsync(
            [ownSource, ownDestination, otherSource, otherDestination, otherUsdAccount],
            [deposit, withdrawal, outgoingTransfer, incomingTransfer, otherCustomerDeposit]);

        using var request = AuthorizedRequest(
            HttpMethod.Get,
            $"/api/transactions?userId={OtherUserId}");
        using var response = await _client.SendAsync(request);

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<TransactionHistoryResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.Equal(20, result.PageSize);
        Assert.Equal(
            [incomingTransfer.Id, outgoingTransfer.Id, withdrawal.Id, deposit.Id],
            result.Items.Select(item => item.Id));
        Assert.DoesNotContain(result.Items, item => item.Id == otherCustomerDeposit.Id);
        Assert.Contains(result.Items, item =>
            item.Id == outgoingTransfer.Id
            && item.SourceAccountId == ownSource.Id
            && item.DestinationAccountId == otherDestination.Id);
        Assert.Contains(result.Items, item =>
            item.Id == incomingTransfer.Id
            && item.SourceAccountId == otherSource.Id
            && item.DestinationAccountId == ownDestination.Id);
        Assert.All(result.Items, item => Assert.Equal("INR", item.Currency));
        Assert.Equal(TransactionType.Deposit, Assert.Single(result.Items, item => item.Id == deposit.Id).TransactionType);
        Assert.Equal(TransactionType.Withdrawal, Assert.Single(result.Items, item => item.Id == withdrawal.Id).TransactionType);
        var depositItem = Assert.Single(result.Items, item => item.Id == deposit.Id);
        Assert.Null(depositItem.SourceAccountId);
        Assert.Equal(ownSource.Id, depositItem.DestinationAccountId);
        Assert.Equal(100, depositItem.Amount);
        Assert.Equal("INR", depositItem.Currency);
        Assert.Equal(TransactionStatus.Completed, depositItem.TransactionStatus);
        Assert.Equal(deposit.Description, depositItem.Description);
        Assert.Equal(deposit.CreatedAt, depositItem.CreatedAt);
        Assert.All(
            result.Items.Where(item => item.TransactionType == TransactionType.Transfer),
            item => Assert.Equal(TransactionStatus.Completed, item.TransactionStatus));
    }

    [Fact]
    public async Task Account_id_filter_returns_only_transactions_involving_that_owned_account()
    {
        var firstAccount = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var secondAccount = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var otherAccount = CreateAccount(OtherUserId, "INR");
        var firstDeposit = CreateTransaction(
            TransactionType.Deposit,
            null,
            firstAccount.Id,
            new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));
        var secondWithdrawal = CreateTransaction(
            TransactionType.Withdrawal,
            secondAccount.Id,
            null,
            new DateTimeOffset(2026, 5, 1, 0, 1, 0, TimeSpan.Zero));
        var accountTransfer = CreateTransaction(
            TransactionType.Transfer,
            firstAccount.Id,
            secondAccount.Id,
            new DateTimeOffset(2026, 5, 1, 0, 2, 0, TimeSpan.Zero));
        var otherDeposit = CreateTransaction(
            TransactionType.Deposit,
            null,
            otherAccount.Id,
            new DateTimeOffset(2026, 5, 1, 0, 3, 0, TimeSpan.Zero));
        await SeedAsync(
            [firstAccount, secondAccount, otherAccount],
            [firstDeposit, secondWithdrawal, accountTransfer, otherDeposit]);

        using var response = await GetAuthorizedAsync(
            $"/api/transactions?accountId={firstAccount.Id}");

        var result = await ReadHistoryResponseAsync(response);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(
            [accountTransfer.Id, firstDeposit.Id],
            result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task Type_filter_accepts_enum_names_case_insensitively()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var destination = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var deposit = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero));
        var withdrawal = CreateTransaction(
            TransactionType.Withdrawal,
            account.Id,
            null,
            new DateTimeOffset(2026, 5, 2, 0, 1, 0, TimeSpan.Zero));
        var transfer = CreateTransaction(
            TransactionType.Transfer,
            account.Id,
            destination.Id,
            new DateTimeOffset(2026, 5, 2, 0, 2, 0, TimeSpan.Zero));
        await SeedAsync([account, destination], [deposit, withdrawal, transfer]);

        using var response = await GetAuthorizedAsync("/api/transactions?type=wItHdRaWaL");

        var result = await ReadHistoryResponseAsync(response);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(withdrawal.Id, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Status_filter_returns_only_transactions_with_the_requested_status()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var pending = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 3, 0, 0, 0, TimeSpan.Zero));
        pending.Status = TransactionStatus.Pending;
        var completed = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 3, 0, 1, 0, TimeSpan.Zero));
        var failed = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 3, 0, 2, 0, TimeSpan.Zero));
        failed.Status = TransactionStatus.Failed;
        await SeedAsync([account], [pending, completed, failed]);

        using var response = await GetAuthorizedAsync("/api/transactions?status=fAiLeD");

        var result = await ReadHistoryResponseAsync(response);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(failed.Id, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task From_date_includes_transactions_from_utc_midnight_onward()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var beforeStart = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 4, 0, 0, 0, TimeSpan.Zero).AddTicks(-1));
        var atStart = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 4, 0, 0, 0, TimeSpan.Zero));
        var laterThatDay = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 4, 23, 59, 0, TimeSpan.Zero));
        await SeedAsync([account], [beforeStart, atStart, laterThatDay]);

        using var response = await GetAuthorizedAsync(
            "/api/transactions?fromDate=2026-05-04");

        var result = await ReadHistoryResponseAsync(response);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(
            [laterThatDay.Id, atStart.Id],
            result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task To_date_includes_transactions_later_on_that_utc_date()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var atStart = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 5, 0, 0, 0, TimeSpan.Zero));
        var lateOnDate = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 5, 23, 59, 59, TimeSpan.Zero).AddTicks(9_999_999));
        var nextDay = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 6, 0, 0, 0, TimeSpan.Zero));
        await SeedAsync([account], [atStart, lateOnDate, nextDay]);

        using var response = await GetAuthorizedAsync(
            "/api/transactions?toDate=2026-05-05");

        var result = await ReadHistoryResponseAsync(response);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(
            [lateOnDate.Id, atStart.Id],
            result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task Combined_filters_are_applied_together()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var destination = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var matching = CreateTransaction(
            TransactionType.Transfer,
            account.Id,
            destination.Id,
            new DateTimeOffset(2026, 5, 7, 12, 0, 0, TimeSpan.Zero));
        var wrongType = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            new DateTimeOffset(2026, 5, 7, 13, 0, 0, TimeSpan.Zero));
        var wrongStatus = CreateTransaction(
            TransactionType.Transfer,
            account.Id,
            destination.Id,
            new DateTimeOffset(2026, 5, 7, 14, 0, 0, TimeSpan.Zero));
        wrongStatus.Status = TransactionStatus.Failed;
        var wrongDate = CreateTransaction(
            TransactionType.Transfer,
            account.Id,
            destination.Id,
            new DateTimeOffset(2026, 5, 8, 0, 0, 0, TimeSpan.Zero));
        await SeedAsync(
            [account, destination],
            [matching, wrongType, wrongStatus, wrongDate]);

        using var response = await GetAuthorizedAsync(
            $"/api/transactions?accountId={account.Id}&type=transfer&status=completed" +
            "&fromDate=2026-05-07&toDate=2026-05-07");

        var result = await ReadHistoryResponseAsync(response);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(matching.Id, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Account_id_owned_by_another_customer_returns_empty_history()
    {
        var customerAccount = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var otherAccount = CreateAccount(OtherUserId, "INR");
        var crossCustomerTransfer = CreateTransaction(
            TransactionType.Transfer,
            customerAccount.Id,
            otherAccount.Id,
            new DateTimeOffset(2026, 5, 9, 0, 0, 0, TimeSpan.Zero));
        await SeedAsync([customerAccount, otherAccount], [crossCustomerTransfer]);

        using var response = await GetAuthorizedAsync(
            $"/api/transactions?accountId={otherAccount.Id}");

        var result = await ReadHistoryResponseAsync(response);
        Assert.Equal(0, result.TotalCount);
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Page);
        Assert.Equal(20, result.PageSize);
    }

    [Theory]
    [InlineData("?accountId=not-a-guid")]
    public async Task Invalid_account_id_is_rejected(string query)
    {
        using var response = await GetAuthorizedAsync("/api/transactions" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("?type=Cash")]
    [InlineData("?type=100")]
    [InlineData("?status=InProgress")]
    [InlineData("?status=100")]
    public async Task Invalid_type_or_status_is_rejected(string query)
    {
        using var response = await GetAuthorizedAsync("/api/transactions" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("?fromDate=2026-02-30")]
    [InlineData("?fromDate=2026-5-01")]
    [InlineData("?toDate=not-a-date")]
    [InlineData("?toDate=2026-05-01T00:00:00Z")]
    public async Task Invalid_date_is_rejected(string query)
    {
        using var response = await GetAuthorizedAsync("/api/transactions" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task From_date_after_to_date_is_rejected()
    {
        using var response = await GetAuthorizedAsync(
            "/api/transactions?fromDate=2026-05-02&toDate=2026-05-01");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Customer_can_retrieve_their_deposit()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var transaction = CreateTransaction(
            TransactionType.Deposit,
            null,
            account.Id,
            DateTimeOffset.UtcNow);
        await SeedAsync([account], [transaction]);

        using var response = await GetAuthorizedAsync($"/api/transactions/{transaction.Id}");

        await AssertTransactionResponseAsync(response, transaction, "INR");
    }

    [Fact]
    public async Task Customer_can_retrieve_their_withdrawal()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var transaction = CreateTransaction(
            TransactionType.Withdrawal,
            account.Id,
            null,
            DateTimeOffset.UtcNow);
        await SeedAsync([account], [transaction]);

        using var response = await GetAuthorizedAsync($"/api/transactions/{transaction.Id}");

        await AssertTransactionResponseAsync(response, transaction, "INR");
    }

    [Fact]
    public async Task Customer_can_retrieve_their_transfer()
    {
        var sourceAccount = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var destinationAccount = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var transaction = CreateTransaction(
            TransactionType.Transfer,
            sourceAccount.Id,
            destinationAccount.Id,
            DateTimeOffset.UtcNow);
        await SeedAsync([sourceAccount, destinationAccount], [transaction]);

        using var response = await GetAuthorizedAsync($"/api/transactions/{transaction.Id}");

        await AssertTransactionResponseAsync(response, transaction, "INR");
    }

    [Fact]
    public async Task Both_customers_can_retrieve_a_cross_customer_transfer()
    {
        var sourceAccount = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var destinationAccount = CreateAccount(OtherUserId, "INR");
        var transaction = CreateTransaction(
            TransactionType.Transfer,
            sourceAccount.Id,
            destinationAccount.Id,
            DateTimeOffset.UtcNow);
        await SeedAsync([sourceAccount, destinationAccount], [transaction]);

        using var sourceResponse = await GetAuthorizedAsync($"/api/transactions/{transaction.Id}");
        await AssertTransactionResponseAsync(sourceResponse, transaction, "INR");

        using var destinationRequest = AuthorizedRequest(
            HttpMethod.Get,
            $"/api/transactions/{transaction.Id}",
            userId: OtherUserId);
        using var destinationResponse = await _client.SendAsync(destinationRequest);
        await AssertTransactionResponseAsync(destinationResponse, transaction, "INR");
    }

    [Fact]
    public async Task Customer_cannot_retrieve_a_transaction_involving_only_other_customers_accounts()
    {
        var otherSource = CreateAccount(OtherUserId, "INR");
        var otherDestination = CreateAccount(OtherUserId, "INR");
        var transaction = CreateTransaction(
            TransactionType.Transfer,
            otherSource.Id,
            otherDestination.Id,
            DateTimeOffset.UtcNow);
        await SeedAsync([otherSource, otherDestination], [transaction]);

        using var response = await GetAuthorizedAsync($"/api/transactions/{transaction.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Nonexistent_transaction_returns_not_found()
    {
        await SeedAsync([], []);

        using var response = await GetAuthorizedAsync($"/api/transactions/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_individual_transaction_request_is_rejected()
    {
        using var response = await _client.GetAsync($"/api/transactions/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_retrieve_an_individual_transaction()
    {
        using var request = AuthorizedRequest(
            HttpMethod.Get,
            $"/api/transactions/{Guid.NewGuid()}",
            "Admin");
        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_request_is_rejected()
    {
        using var response = await _client.GetAsync("/api/transactions");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Admin_request_is_forbidden()
    {
        using var request = AuthorizedRequest(HttpMethod.Get, "/api/transactions", "Admin");
        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Default_pagination_returns_first_twenty_and_total_count()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var transactions = Enumerable.Range(0, 23)
            .Select(index => CreateTransaction(
                TransactionType.Deposit,
                null,
                account.Id,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(index)))
            .ToArray();
        await SeedAsync([account], transactions);
        var expected = transactions
            .OrderByDescending(transaction => transaction.CreatedAt)
            .ThenByDescending(transaction => transaction.Id)
            .Take(20)
            .Select(transaction => transaction.Id);

        using var response = await GetAuthorizedAsync("/api/transactions");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<TransactionHistoryResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(23, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.Equal(20, result.PageSize);
        Assert.Equal(expected, result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task Custom_page_and_page_size_return_the_requested_slice_and_total_count()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var transactions = Enumerable.Range(0, 8)
            .Select(index => CreateTransaction(
                TransactionType.Deposit,
                null,
                account.Id,
                new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(index)))
            .ToArray();
        await SeedAsync([account], transactions);
        var expected = transactions
            .OrderByDescending(transaction => transaction.CreatedAt)
            .ThenByDescending(transaction => transaction.Id)
            .Skip(3)
            .Take(3)
            .Select(transaction => transaction.Id);

        using var response = await GetAuthorizedAsync("/api/transactions?page=2&pageSize=3");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<TransactionHistoryResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(8, result.TotalCount);
        Assert.Equal(2, result.Page);
        Assert.Equal(3, result.PageSize);
        Assert.Equal(expected, result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task Maximum_page_size_is_accepted_and_larger_page_sizes_are_rejected()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var transactions = Enumerable.Range(0, 105)
            .Select(index => CreateTransaction(
                TransactionType.Deposit,
                null,
                account.Id,
                new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(index)))
            .ToArray();
        await SeedAsync([account], transactions);

        using var maxResponse = await GetAuthorizedAsync("/api/transactions?pageSize=100");

        Assert.True(
            maxResponse.StatusCode == HttpStatusCode.OK,
            await maxResponse.Content.ReadAsStringAsync());
        var result = await maxResponse.Content.ReadFromJsonAsync<TransactionHistoryResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(105, result.TotalCount);
        Assert.Equal(100, result.PageSize);
        Assert.Equal(100, result.Items.Count);

        using var invalidResponse = await GetAuthorizedAsync("/api/transactions?pageSize=101");

        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
    }

    [Theory]
    [InlineData("?page=0")]
    [InlineData("?page=-1")]
    [InlineData("?page=abc")]
    [InlineData("?pageSize=0")]
    [InlineData("?pageSize=-1")]
    [InlineData("?pageSize=101")]
    [InlineData("?pageSize=abc")]
    public async Task Invalid_page_values_are_rejected(string query)
    {
        using var response = await GetAuthorizedAsync("/api/transactions" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Empty_history_returns_zero_count_and_empty_items()
    {
        await SeedAsync([], []);

        using var response = await GetAuthorizedAsync("/api/transactions");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<TransactionHistoryResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(0, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.Equal(20, result.PageSize);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Equal_created_at_values_are_ordered_by_id_descending()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var createdAt = new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero);
        var transactions = new[]
        {
            CreateTransaction(TransactionType.Deposit, null, account.Id, createdAt,
                Guid.Parse("00000000-0000-0000-0000-000000000001")),
            CreateTransaction(TransactionType.Deposit, null, account.Id, createdAt,
                Guid.Parse("00000000-0000-0000-0000-000000000003")),
            CreateTransaction(TransactionType.Deposit, null, account.Id, createdAt,
                Guid.Parse("00000000-0000-0000-0000-000000000002"))
        };
        await SeedAsync([account], transactions);

        using var response = await GetAuthorizedAsync("/api/transactions");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<TransactionHistoryResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(
            [
                Guid.Parse("00000000-0000-0000-0000-000000000003"),
                Guid.Parse("00000000-0000-0000-0000-000000000002"),
                Guid.Parse("00000000-0000-0000-0000-000000000001")
            ],
            result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task Transaction_without_explicit_created_at_uses_utc_initializer_in_sqlite()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var transaction = new Transaction
        {
            Id = Guid.NewGuid(),
            DestinationAccountId = account.Id,
            Amount = 100,
            Type = TransactionType.Deposit,
            Status = TransactionStatus.Completed
        };
        var expectedCreatedAt = transaction.CreatedAt;
        await SeedAsync([account], [transaction]);

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var createdAtProperty = context.Model
            .FindEntityType(typeof(Transaction))!
            .FindProperty(nameof(Transaction.CreatedAt))!;
        var persistedCreatedAt = await context.Transactions
            .Where(item => item.Id == transaction.Id)
            .Select(item => item.CreatedAt)
            .SingleAsync();

        Assert.Null(createdAtProperty.GetDefaultValueSql());
        Assert.Equal(
            Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never,
            createdAtProperty.ValueGenerated);
        Assert.Equal(expectedCreatedAt, persistedCreatedAt);
        Assert.Equal(TimeSpan.Zero, persistedCreatedAt.Offset);
        Assert.True(persistedCreatedAt.UtcTicks > 0);
    }

    private async Task SeedAsync(
        IReadOnlyCollection<Account> accounts,
        IReadOnlyCollection<Transaction> transactions)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Transactions.ExecuteDeleteAsync();
        await context.Accounts.ExecuteDeleteAsync();

        if (!await context.Users.AnyAsync(user => user.Id == OtherUserId))
        {
            context.Users.Add(new User
            {
                Id = OtherUserId,
                FullName = "Other Customer",
                Email = "other-transaction-customer@example.com",
                NormalizedEmail = "OTHER-TRANSACTION-CUSTOMER@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });
        }

        context.Accounts.AddRange(accounts);
        context.Transactions.AddRange(transactions);
        await context.SaveChangesAsync();
    }

    private static Account CreateAccount(Guid userId, string currency) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        AccountNumber = Interlocked.Increment(ref _accountNumber).ToString("D12"),
        AccountType = AccountType.Checking,
        Currency = currency,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static Transaction CreateTransaction(
        TransactionType type,
        Guid? sourceAccountId,
        Guid? destinationAccountId,
        DateTimeOffset createdAt,
        Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        SourceAccountId = sourceAccountId,
        DestinationAccountId = destinationAccountId,
        Amount = 100,
        Type = type,
        Status = TransactionStatus.Completed,
        Description = $"History {type}",
        CreatedAt = createdAt
    };

    private HttpRequestMessage AuthorizedRequest(
        HttpMethod method,
        string path,
        string role = "Customer",
        Guid? userId = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(userId ?? AuthenticationApiFactory.UserId, role));
        return request;
    }

    private Task<HttpResponseMessage> GetAuthorizedAsync(string path) =>
        _client.SendAsync(AuthorizedRequest(HttpMethod.Get, path));

    private static string CreateToken(Guid userId, string role)
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            issuer: AuthenticationApiFactory.Issuer,
            audience: AuthenticationApiFactory.Audience,
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim("role", role),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            ],
            notBefore: now.AddSeconds(-1),
            expires: now.AddMinutes(15),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(AuthenticationApiFactory.SigningKey),
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<TransactionHistoryResponseDto> ReadHistoryResponseAsync(
        HttpResponseMessage response)
    {
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<TransactionHistoryResponseDto>();
        Assert.NotNull(result);
        return result;
    }

    private static async Task AssertTransactionResponseAsync(
        HttpResponseMessage response,
        Transaction transaction,
        string currency)
    {
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<TransactionHistoryItemDto>();
        Assert.NotNull(result);
        Assert.Equal(transaction.Id, result.Id);
        Assert.Equal(transaction.SourceAccountId, result.SourceAccountId);
        Assert.Equal(transaction.DestinationAccountId, result.DestinationAccountId);
        Assert.Equal(transaction.Amount, result.Amount);
        Assert.Equal(currency, result.Currency);
        Assert.Equal(transaction.Type, result.TransactionType);
        Assert.Equal(transaction.Status, result.TransactionStatus);
        Assert.Equal(transaction.Description, result.Description);
        Assert.Equal(transaction.CreatedAt, result.CreatedAt);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var actualFields = document.RootElement
            .EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal);
        var expectedFields = new[]
        {
            "amount",
            "createdAt",
            "currency",
            "description",
            "destinationAccountId",
            "id",
            "sourceAccountId",
            "transactionStatus",
            "transactionType"
        }.OrderBy(name => name, StringComparer.Ordinal);
        Assert.Equal(expectedFields, actualFields);
    }
}
