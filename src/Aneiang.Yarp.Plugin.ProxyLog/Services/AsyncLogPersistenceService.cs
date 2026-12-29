using System.Threading.Channels;
using Aneiang.Yarp.Infrastructure.Middleware;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Plugins;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Plugin.ProxyLog.Services;

/// <summary>
/// Background service that consumes log entries from ProxyLogStore's persistence Channel
/// and writes batches to SQLite via SqliteProxyLogWriter.
/// </summary>
/// <remarks>
/// Flow: ProxyLogStore.Add() → bounded Channel → AsyncLogPersistenceService → SqliteProxyLogWriter → SQLite
///
/// Features:
/// - Batch writes: accumulates up to 100 entries or flushes every 500ms
/// - Hourly cleanup: deletes expired meta/body rows + WAL checkpoint
/// - DroppedCount: tracks Channel-full drops (also tracked by ProxyLogStore)
/// - WrittenCount: total entries successfully persisted
/// - Implements IProxyLogPersistenceService for DI access to stats
/// </remarks>
public sealed class AsyncLogPersistenceService : IProxyLogPersistenceService, IPluginRuntimeResource
{
    private readonly ProxyLogStore _logStore;
    private readonly SqliteProxyLogWriter _writer;
    private readonly ProxyLogRuntimeSettings _runtimeSettings;
    private readonly IGatewayPluginManager _pluginManager;
    private readonly ILogger<AsyncLogPersistenceService> _logger;
    private long _writtenCount;
    private CancellationTokenSource? _cts;
    private Task? _consumeTask;
    private Task? _cleanupTask;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _stoppedAt;
    private Exception? _lastError;
    private long _failureCount;

    public string PluginId => "proxy-log";
    public string ResourceId => "proxy-log:channel-sqlite-writer";
    public string ResourceType => "channel-writer";

    public AsyncLogPersistenceService(
        ProxyLogStore logStore,
        SqliteProxyLogWriter writer,
        ProxyLogRuntimeSettings runtimeSettings,
        IGatewayPluginManager pluginManager,
        ILogger<AsyncLogPersistenceService> logger
    )
    {
        _logStore = logStore;
        _writer = writer;
        _runtimeSettings = runtimeSettings;
        _pluginManager = pluginManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public long DroppedCount => _logStore.DroppedCount;

    /// <inheritdoc />
    public long WrittenCount => Volatile.Read(ref _writtenCount);

    public ValueTask StartResourceAsync(CancellationToken cancellationToken)
    {
        if (_consumeTask is { IsCompleted: false })
            return ValueTask.CompletedTask;
        var settings = _runtimeSettings.Current;
        _logger.LogInformation(
            "AsyncLogPersistenceService starting: enabled={Enabled}, meta={MetaDays}d, body={BodyDays}d",
            settings.PersistenceEnabled,
            settings.MetaRetentionDays,
            settings.BodyRetentionDays
        );
        _lastError = null;
        _startedAt = DateTimeOffset.UtcNow;
        _cts = new CancellationTokenSource();
        _consumeTask = Task.Run(() => ConsumeLoopAsync(_cts.Token), CancellationToken.None);
        _cleanupTask = Task.Run(() => CleanupLoopAsync(_cts.Token), CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    public async ValueTask StopResourceAsync(CancellationToken cancellationToken)
    {
        if (_consumeTask is null)
            return;
        _cts?.Cancel();
        try
        {
            await _consumeTask.WaitAsync(cancellationToken);
            if (_cleanupTask is not null)
                await _cleanupTask.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _lastError = ex;
            Interlocked.Increment(ref _failureCount);
            _logger.LogWarning(ex, "AsyncLogPersistenceService stopped with error");
        }
        _cts?.Dispose();
        _cts = null;
        _consumeTask = null;
        _cleanupTask = null;
        _stoppedAt = DateTimeOffset.UtcNow;
        _logger.LogInformation(
            "AsyncLogPersistenceService stopped. Written: {WrittenCount}, Dropped: {DroppedCount}",
            WrittenCount,
            DroppedCount
        );
    }

    public ValueTask<PluginRuntimeResourceSnapshot> CheckHealthAsync(
        CancellationToken cancellationToken = default
    )
    {
        var running = _consumeTask is { IsCompleted: false };
        var health =
            _lastError is not null ? PluginResourceHealthStatus.Faulted
            : running ? PluginResourceHealthStatus.Healthy
            : PluginResourceHealthStatus.Stopped;
        return ValueTask.FromResult(
            new PluginRuntimeResourceSnapshot(
                ResourceId,
                ResourceType,
                running,
                health,
                _startedAt,
                _stoppedAt,
                _lastError?.Message,
                new Dictionary<string, long>
                {
                    ["writtenEntries"] = WrittenCount,
                    ["droppedEntries"] = DroppedCount,
                    ["failures"] = Interlocked.Read(ref _failureCount),
                    ["memoryBytes"] = _logStore.GetEstimatedMemoryBytes(),
                }
            )
        );
    }

    private async Task ConsumeLoopAsync(CancellationToken ct)
    {
        const int batchSize = 100;
        var main = _logStore.PersistenceReader;
        var priority = _logStore.PriorityReader;
        var batch = new List<LogEntry>(batchSize);

        // Drain the priority lane first; returns true when anything was read.
        bool DrainPriority()
        {
            var added = false;
            while (batch.Count < batchSize && priority.TryRead(out var entry))
            {
                batch.Add(entry);
                added = true;
            }
            return added;
        }

        try
        {
            while (true)
            {
                batch.Clear();
                DrainPriority();

                // The main lane can stay idle for a long time while error/slow entries arrive
                // only on the priority lane. Waiting on both lanes here (and below) prevents
                // those incident entries from being stranded until unrelated traffic appears.
                if (batch.Count == 0)
                {
                    using var idleWaitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    try
                    {
                        if (!await WaitForEitherLaneAsync(main, priority, idleWaitCts))
                            break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                }

                using var flushDelay = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                while (batch.Count < batchSize)
                {
                    // Both lanes completed and drained: nothing more will ever arrive.
                    if (
                        main.Completion.IsCompleted
                        && priority.Completion.IsCompleted
                        && batch.Count == 0
                    )
                        return;

                    // Always check priority first, then the main lane.
                    DrainPriority();
                    while (batch.Count < batchSize && main.TryRead(out var entry))
                        batch.Add(entry);
                    DrainPriority();

                    if (batch.Count >= batchSize || flushDelay.IsCancellationRequested)
                        break;

                    // Wait for either lane. A short timeout lets a priority entry arriving
                    // during a quiet main lane be picked up promptly.
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(
                        flushDelay.Token,
                        ct
                    );
                    try
                    {
                        await WaitForEitherLaneAsync(main, priority, waitCts);
                    }
                    catch (OperationCanceledException)
                        when (flushDelay.IsCancellationRequested || ct.IsCancellationRequested)
                    {
                        break;
                    }
                }

                await FlushBatchAsync(batch, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Forced shutdown after graceful drain timed out.
        }
        finally
        {
            batch.Clear();
            while (priority.TryRead(out var entry))
            {
                batch.Add(entry);
                if (batch.Count < batchSize)
                    continue;

                await FlushBatchAsync(batch, CancellationToken.None);
                batch.Clear();
            }
            while (main.TryRead(out var entry))
            {
                batch.Add(entry);
                if (batch.Count < batchSize)
                    continue;

                await FlushBatchAsync(batch, CancellationToken.None);
                batch.Clear();
            }

            if (batch.Count > 0)
                await FlushBatchAsync(batch, CancellationToken.None);
        }
    }

    /// <summary>
    /// Waits for data on either lane, cancelling the loser and observing its exception so
    /// cancellation never surfaces as an unobserved task exception.
    /// </summary>
    private static async Task<bool> WaitForEitherLaneAsync(
        ChannelReader<LogEntry> main,
        ChannelReader<LogEntry> priority,
        CancellationTokenSource waitCts
    )
    {
        var mainWait = main.WaitToReadAsync(waitCts.Token).AsTask();
        var priorityWait = priority.WaitToReadAsync(waitCts.Token).AsTask();
        var winner = await Task.WhenAny(mainWait, priorityWait);
        waitCts.Cancel();
        var loser = ReferenceEquals(winner, mainWait) ? priorityWait : mainWait;
        _ = loser.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return await winner;
    }

    /// <summary>
    /// Independent retention loop. Keeping cleanup off the consume loop means a large
    /// DELETE backlog can never stall log ingestion — the two share only the SQLite
    /// write lock, and cleanup commits in bounded chunks.
    /// </summary>
    private async Task CleanupLoopAsync(CancellationToken ct)
    {
        // Delay the first pass so startup is not spent deleting before the service is warm.
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var settings = _runtimeSettings.Current;
                await _writer.CleanupAsync(
                    settings.MetaRetentionDays,
                    settings.BodyRetentionDays,
                    ct
                );
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Cleanup is best-effort; a failure here must not take down the service.
            _lastError = ex;
            Interlocked.Increment(ref _failureCount);
            _logger.LogWarning(ex, "Log retention loop stopped with error");
        }
    }

    private async Task FlushBatchAsync(IReadOnlyCollection<LogEntry> batch, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                // Bound each flush so a contended SQLite write lock can never wedge the
                // consumer loop: timeouts fall through to the existing retry / drop path.
                await _writer.WriteBatchAsync(batch, ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
                Interlocked.Add(ref _writtenCount, batch.Count);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < 3)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to write {Count} entries to SQLite (attempt {Attempt}/3)",
                    batch.Count,
                    attempt
                );
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to write {Count} entries to SQLite after 3 attempts; batch dropped",
                    batch.Count
                );
            }
        }
    }
}
