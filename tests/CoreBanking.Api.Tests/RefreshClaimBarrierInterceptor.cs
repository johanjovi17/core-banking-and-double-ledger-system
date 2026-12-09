using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreBanking.Api.Tests;

public sealed class RefreshClaimBarrierInterceptor : DbTransactionInterceptor
{
    private TaskCompletionSource<bool> _barrier = CreateBarrier();
    private int _expectedArrivals;
    private int _arrivals;
    private int _armed;

    public void Arm(int expectedArrivals)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedArrivals, 2);

        _barrier = CreateBarrier();
        _expectedArrivals = expectedArrivals;
        _arrivals = 0;
        Volatile.Write(ref _armed, 1);
    }

    public void Disarm()
    {
        Volatile.Write(ref _armed, 0);
        _barrier.TrySetResult(true);
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _armed) == 0)
        {
            return ValueTask.FromResult(result);
        }

        return WaitForConcurrentRotationsAsync(result, cancellationToken);
    }

    private async ValueTask<InterceptionResult<DbTransaction>> WaitForConcurrentRotationsAsync(
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _arrivals) >= _expectedArrivals)
        {
            Volatile.Write(ref _armed, 0);
            _barrier.TrySetResult(true);
        }

        await _barrier.Task.WaitAsync(cancellationToken);
        return result;
    }

    private static TaskCompletionSource<bool> CreateBarrier() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
