using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The provider tests that measure real time (a silence between the chunks of a stream, a timeout) run alone, one after the other: under the full run the thread pool is
/// starved by the other tests and a gap of a few hundred milliseconds stretches past any margin. The tests of the four classes in it are fast and do not depend on each other.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AiTimingCollection
{
    public const string Name = "Timing";
}
