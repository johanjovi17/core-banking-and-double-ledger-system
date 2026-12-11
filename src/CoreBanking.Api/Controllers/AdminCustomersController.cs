using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoreBanking.Api.Controllers;

[ApiController]
[Route("api/admin/customers")]
[Authorize(Roles = nameof(UserRole.Admin))]
public sealed class AdminCustomersController : ControllerBase
{
    private readonly AdminCustomerService _adminCustomerService;

    public AdminCustomersController(AdminCustomerService adminCustomerService)
    {
        _adminCustomerService = adminCustomerService;
    }

    [HttpGet]
    public async Task<ActionResult<AdminCustomerListResponseDto>> GetCustomers(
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

        var customers = await _adminCustomerService.GetCustomersAsync(
            page,
            pageSize,
            cancellationToken);
        return Ok(customers);
    }

    [HttpGet("{customerId:guid}")]
    public async Task<ActionResult<AdminCustomerDetailsDto>> GetCustomer(
        Guid customerId,
        CancellationToken cancellationToken)
    {
        var customer = await _adminCustomerService.GetCustomerAsync(
            customerId,
            cancellationToken);
        return customer is null ? NotFound() : Ok(customer);
    }
}
