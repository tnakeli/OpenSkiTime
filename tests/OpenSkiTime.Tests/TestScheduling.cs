using Xunit;

#if SERIAL_CORE_TESTS
// The small CI machines already split this project into separate shards.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
#else
// Bound local disk contention while allowing unrelated classes to overlap.
[assembly: CollectionBehavior(MaxParallelThreads = 4)]
#endif

namespace OpenSkiTime.Tests;

// Keep unrelated writes out of latency measurements and the process-wide SQLite observer.
[CollectionDefinition(DisableParallelization = true)]
public sealed class IsolatedDatabaseTests;
