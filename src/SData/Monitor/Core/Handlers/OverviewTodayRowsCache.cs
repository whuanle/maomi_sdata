using SData.Store;
using SData.Store.Core;

namespace SData.Monitor.Handlers;

/// <summary>
/// 进程内复用总览的今日行数，合并并发刷新。
/// </summary>
public sealed class OverviewTodayRowsCache(IStoreInfo storeInfo, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private static readonly (string Prefix, string Name, string StatsKey)[] DomainDefinitions =
    [
        (TimeTables.LogsPrefix, "logs", "log"),
        (TimeTables.TracesPrefix, "traces", "trace"),
        (TimeTables.MetricsPrefix, "metrics", "metric"),
        (TimeTables.IotPrefix, "iot", "telemetry"),
        (TimeTables.RumEventPrefix, "rum_event", "rumevent"),
        (TimeTables.RumSessionPrefix, "rum_session", "rumsession"),
        (TimeTables.RumReplayPrefix, "rum_replay", "rumreplay"),
    ];

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private Snapshot? _snapshot;

    internal static IReadOnlyList<(string Prefix, string Name, string StatsKey)> Domains => DomainDefinitions;

    internal async ValueTask<IReadOnlyDictionary<string, long>> GetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadCurrent(clock.GetUtcNow()) is { } cached)
        {
            return cached.Rows;
        }

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            var today = clock.GetUtcNow();
            if (ReadCurrent(today) is { } current)
            {
                return current.Rows;
            }

            var tables = DomainDefinitions.Select(domain => (domain.Name, TimeTables.Name(domain.Prefix, today))).ToArray();
            var rows = await storeInfo.CountTablesAsync(tables, cancellationToken);
            var snapshot = new Snapshot(today.UtcDateTime.Date, clock.GetTimestamp(), new Dictionary<string, long>(rows, StringComparer.Ordinal));
            Volatile.Write(ref _snapshot, snapshot);
            return snapshot.Rows;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _refreshGate.Dispose();

    private Snapshot? ReadCurrent(DateTimeOffset today)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        return snapshot is not null && snapshot.UtcDate == today.UtcDateTime.Date && clock.GetElapsedTime(snapshot.CompletedAt) < CacheTtl
            ? snapshot
            : null;
    }

    private sealed record Snapshot(DateTime UtcDate, long CompletedAt, IReadOnlyDictionary<string, long> Rows);
}
