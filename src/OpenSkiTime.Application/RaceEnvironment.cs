using System.Security.Cryptography;

namespace OpenSkiTime.Application;

/// <summary>
/// What a race takes from outside its own data and its timing devices: the present time, new identities, draw seeds and the
/// name of the person signed in to the computer. Whatever of these is saved in an event file or published comes from here,
/// so a rehearsal can run the same race again. The application always uses <see cref="System"/>.
/// </summary>
public sealed record RaceEnvironment(TimeProvider Clock, Func<Guid> NewId, Func<string> NewDrawSeed, string AccountName)
{
    /// <summary>Identities of requests, which only name a request in the change log.</summary>
    public Func<Guid> NewRequestId { get; init; } = Guid.NewGuid;

    public static RaceEnvironment System { get; } = new(TimeProvider.System, Guid.NewGuid,
        () => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), Environment.UserName);
}
