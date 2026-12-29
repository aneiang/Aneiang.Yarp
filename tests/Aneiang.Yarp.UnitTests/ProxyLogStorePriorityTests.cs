using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Services;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Verifies the priority lane: incident evidence (errors / slow calls) is routed separately
/// from routine traffic, so a saturated main channel drops routine logs first.
/// </summary>
public class ProxyLogStorePriorityTests
{
    private static LogEntry Entry(
        string level,
        double elapsedMs = 5,
        LogEventType eventType = LogEventType.ProxyResponse
    ) =>
        new()
        {
            Timestamp = DateTime.UtcNow,
            EventType = eventType,
            Level = level,
            Method = "GET",
            UpstreamPath = "/api",
            StatusCode = level == "Error" ? 500 : 200,
            ElapsedMs = elapsedMs,
        };

    [Fact]
    public void Add_ErrorEntry_GoesToPriorityLane()
    {
        var store = new ProxyLogStore();

        store.Add(Entry("Error"));

        Assert.True(store.PriorityReader.TryRead(out var entry));
        Assert.Equal("Error", entry.Level);
        Assert.False(store.PersistenceReader.TryRead(out _));
    }

    [Fact]
    public void Add_SlowEntry_GoesToPriorityLane()
    {
        var store = new ProxyLogStore();

        store.Add(Entry("Information", elapsedMs: 1500));

        Assert.True(store.PriorityReader.TryRead(out _));
        Assert.False(store.PersistenceReader.TryRead(out _));
    }

    [Fact]
    public void Add_RoutineEntry_GoesToMainLane()
    {
        var store = new ProxyLogStore();

        store.Add(Entry("Information", elapsedMs: 12));

        Assert.True(store.PersistenceReader.TryRead(out _));
        Assert.False(store.PriorityReader.TryRead(out _));
    }

    [Fact]
    public void Add_ProxyRequest_StaysInMemoryOnly()
    {
        // Only ProxyResponse is persisted. ProxyRequest remains in the ring buffer for the
        // live panel, halving channel traffic and SQLite rows without losing history detail
        // (the response entry now carries the request-side fields too).
        var store = new ProxyLogStore();

        store.Add(Entry("Information", eventType: LogEventType.ProxyRequest));

        Assert.False(store.PersistenceReader.TryRead(out _));
        Assert.False(store.PriorityReader.TryRead(out _));
        Assert.Equal(1, store.GetRecent(10).BufferSize);
    }

    [Fact]
    public void Add_MainLaneFull_ErrorStillAdmittedViaPriority()
    {
        // Main lane capacity 2, priority lane >= 64: flood the main lane with routine
        // entries, then an error must still find a slot instead of being dropped.
        var store = new ProxyLogStore(channelCapacity: 2);
        store.Add(Entry("Information"));
        store.Add(Entry("Information"));

        store.Add(Entry("Error"));

        Assert.Equal(0, store.DroppedCount);
        Assert.True(store.PriorityReader.TryRead(out var error));
        Assert.Equal("Error", error.Level);
    }
}
