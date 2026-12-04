
using CoreBanking.Api.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Controllers;

[ApiController]
[Route("api/database")]
public class DatabaseController : ControllerBase
{
    private readonly ApplicationDbContext _context;

    public DatabaseController(ApplicationDbContext context)
    {
        _context = context;
    }

    [HttpGet("check")]
    public async Task<IActionResult> CheckConnection()
    {
        var connected = await _context.Database.CanConnectAsync();

        if (!connected)
        {
            return StatusCode(503, "Database connection failed.");
        }

        return Ok("Successfully connected to PostgreSQL!");
    }
}
