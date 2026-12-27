using OpenSkiTime.Application;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class OrderedGateTests : IDisposable
{
    private readonly OrderedGate _series = new(GateLevel.Series);
    private readonly OrderedGate _timing = new(GateLevel.Timing);
    private readonly OrderedGate _write = new(GateLevel.StoreWrite);

    public void Dispose() { _series.Dispose(); _timing.Dispose(); _write.Dispose(); }

    [Fact]
    public async Task GatesAreTakenInTheirOrderAndInAnyOrderOnceTheyAreFree()
    {
        await _series.WaitAsync(); await _timing.WaitAsync(); await _write.WaitAsync();
        _write.Release(); await _write.WaitAsync(); _write.Release();
        _timing.Release(); _series.Release();
        await _write.WaitAsync(); _write.Release();
        await _series.WaitAsync(); _series.Release();
    }

    [Fact]
    public async Task ALowerGateIsRefusedWhileAHigherOneIsHeldAlsoInACalledMethod()
    {
        await _write.WaitAsync();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(TakeSeriesAsync);
        Assert.Equal("Lock order: the Series gate was asked for while the StoreWrite gate is held.", refused.Message);
        _write.Release();
        await TakeSeriesAsync();

        async Task TakeSeriesAsync() { await Task.Yield(); await _series.WaitAsync(); _series.Release(); }
    }

    [Fact]
    public async Task TwoGatesOfOneLevelAreNeverHeldTogether()
    {
        using var clocks = new OrderedGate(GateLevel.Timing);
        await _timing.WaitAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => clocks.WaitAsync());
        _timing.Release();
        await clocks.WaitAsync(); clocks.Release();
    }

    [Fact]
    public async Task AGateIsNotTakenAgainByTheCodeThatHoldsIt()
    {
        await _series.WaitAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _series.WaitAsync());
        _series.Release();
        await _series.WaitAsync(); _series.Release();
    }

    [Fact]
    public async Task WorkThatGoesOnByItselfWaitsForTheGateItWasStartedUnder()
    {
        await _timing.WaitAsync();
        await _write.WaitAsync();
        var work = Task.Run(async () => { OrderedGate.StartOwnWork(); await _timing.WaitAsync(); _timing.Release(); });
        _write.Release();
        Assert.False(work.IsCompleted);
        _timing.Release();
        await work;
    }

    [Fact]
    public async Task AGateReleasedOutOfTurnIsForgottenAndTheOthersStillCount()
    {
        await _series.WaitAsync(); await _timing.WaitAsync();
        _series.Release();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _series.WaitAsync());
        _timing.Release();
        await _series.WaitAsync(); _series.Release();
    }

    [Fact]
    public async Task ACancelledWaitHoldsNothing()
    {
        // Somebody else holds the write gate.
        await Task.Run(() => _write.WaitAsync());
        using var cancel = new CancellationTokenSource();
        var waiting = _write.WaitAsync(cancel.Token);
        Assert.False(waiting.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        await _series.WaitAsync(); _series.Release();
        _write.Release();
        await _write.WaitAsync(); _write.Release();
    }

    [Fact]
    public async Task WaitersOfTheSameGateFollowEachOther()
    {
        var inside = 0;
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            await _series.WaitAsync();
            Assert.Equal(1, Interlocked.Increment(ref inside));
            await Task.Yield();
            Interlocked.Decrement(ref inside);
            _series.Release();
        })));
    }
}
