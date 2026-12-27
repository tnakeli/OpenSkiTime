namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>A clock that stands still during a step, so nothing depends on how fast the test runs.</summary>
internal sealed class StepClock : TimeProvider
{
    private long _ticks = DateTimeOffset.UnixEpoch.UtcTicks;
    public DateTimeOffset Now { set => Volatile.Write(ref _ticks, value.UtcTicks); }
    public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _ticks), TimeSpan.Zero);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Volatile.Read(ref _ticks);
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}
