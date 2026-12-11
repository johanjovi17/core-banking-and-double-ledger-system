using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class AdminCustomerService
{
    private readonly ApplicationDbContext _context;

    public AdminCustomerService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<AdminCustomerListResponseDto> GetCustomersAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var customers = _context.Users
            .AsNoTracking()
            .Where(user => user.Role == UserRole.Customer);
        var totalCount = await customers.CountAsync(cancellationToken);
        var offset = (int)((long)(page - 1) * pageSize);

        var items = await customers
            .OrderByDescending(user => user.CreatedAt)
            .ThenByDescending(user => user.Id)
            .Skip(offset)
            .Take(pageSize)
            .Select(user => new AdminCustomerListItemDto
            {
                Id = user.Id,
                FullName = user.FullName,
                Email = user.Email,
                CreatedAt = user.CreatedAt,
                AccountCount = _context.Accounts.Count(account => account.UserId == user.Id)
            })
            .ToListAsync(cancellationToken);

        return new AdminCustomerListResponseDto
        {
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            Items = items
        };
    }

    public async Task<AdminCustomerDetailsDto?> GetCustomerAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        var customer = await _context.Users
            .AsNoTracking()
            .Where(user => user.Id == customerId && user.Role == UserRole.Customer)
            .Select(user => new
            {
                user.Id,
                user.FullName,
                user.Email,
                user.CreatedAt
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (customer is null)
        {
            return null;
        }

        var accounts = await _context.Accounts
            .AsNoTracking()
            .Where(account => account.UserId == customerId)
            .OrderByDescending(account => account.CreatedAt)
            .ThenByDescending(account => account.Id)
            .Select(account => new AdminAccountDto
            {
                Id = account.Id,
                AccountNumber = account.AccountNumber,
                AccountType = account.AccountType,
                Currency = account.Currency,
                Balance = account.Balance,
                Status = account.Status,
                CreatedAt = account.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return new AdminCustomerDetailsDto
        {
            Id = customer.Id,
            FullName = customer.FullName,
            Email = customer.Email,
            CreatedAt = customer.CreatedAt,
            Accounts = accounts
        };
    }
}
