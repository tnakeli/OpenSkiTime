using System.Globalization;
using OpenSkiTime.Application;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// The times, identities and draw seeds of a race that is made from a number. The race happens on its own day, whenever the
/// test is run.
/// </summary>
internal sealed class SeededEnvironment
{
    private static readonly TimeSpan s_offset = TimeSpan.FromHours(2);
    private readonly StepClock _clock = new();
    private readonly Random _random;
    private readonly object _gate = new();
    private DateTimeOffset _now = new(RaceOffice.RaceDay.ToDateTime(new(8, 0)), s_offset);

    public SeededEnvironment(int seed)
    {
        _random = new(seed);
        _clock.Now = _now;
        Environment = new(_clock, () => new(Next()), () => Convert.ToHexString(Next()), DesktopRaceDriver.Operator);
    }

    public RaceEnvironment Environment { get; }

    /// <summary>The clock shows when the device sent its input; any other step takes three seconds.</summary>
    public void Before(RaceStep step)
    {
        var next = _now.AddSeconds(3);
        if (step is DeviceSends sent)
        {
            var received = new DateTimeOffset(RaceOffice.RaceDay.ToDateTime(TimeOnly.Parse(sent.At, CultureInfo.InvariantCulture)), s_offset);
            next = received > _now ? received : _now.AddMilliseconds(1);
        }
        _clock.Now = _now = next;
    }

    private byte[] Next()
    {
        var bytes = new byte[16];
        lock (_gate) { _random.NextBytes(bytes); }
        return bytes;
    }
}
