using System.Runtime.CompilerServices;

namespace Vault.Tests;

internal static class TestSetup
{
    /// <summary>
    /// xUnit runs the test classes in parallel, and the client code waits on async calls from worker threads
    /// (RemoteWatcher, MasterLibrary.Refresh in client mode), as the app does on its timers. With the default minimum the
    /// pool adds threads slowly, so under load a test's three-second ping ran out while it waited for a thread and failed
    /// at random. Enough threads from the start keep those timeouts about the server, not the test machine.
    /// </summary>
    [ModuleInitializer]
    internal static void MoreThreads()
    {
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 64), Math.Max(io, 64));
    }
}

/// <summary>
/// Client and server tests with short network timeouts (a 3 s ping, a 5 s sweep). They run on their own after the
/// parallel tests, so the ffmpeg conversions and intro detection running meanwhile never make a timeout run out.
/// Each takes well under a second when the machine is not busy.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NetworkTimingCollection
{
    public const string Name = "Network timing";
}
