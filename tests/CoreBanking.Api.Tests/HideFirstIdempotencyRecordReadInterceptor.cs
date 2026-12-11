using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreBanking.Api.Tests;

public sealed class HideFirstIdempotencyRecordReadInterceptor : DbCommandInterceptor
{
    private int _armed;

    public void ArmNextRead() => Volatile.Write(ref _armed, 1);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _armed) == 1
            && command.CommandText.Contains(
                "\"IdempotencyRecords\"",
                StringComparison.OrdinalIgnoreCase)
            && command.CommandText.TrimStart().StartsWith(
                "SELECT",
                StringComparison.OrdinalIgnoreCase)
            && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
        {
            var whereIndex = command.CommandText.IndexOf(
                "WHERE",
                StringComparison.OrdinalIgnoreCase);
            if (whereIndex < 0)
            {
                throw new InvalidOperationException(
                    "The idempotency lookup query did not contain a WHERE clause.");
            }

            command.CommandText = command.CommandText.Insert(
                whereIndex + "WHERE".Length,
                " 1 = 0 AND");
        }

        return base.ReaderExecutingAsync(
            command,
            eventData,
            result,
            cancellationToken);
    }
}
