using System.Collections.Concurrent;
using SData.Store.Models;

namespace SData.Ingest;

/// <summary>消息消费运行态快照（由 Monitor 暴露，不含连接凭据）.</summary>
public class MqRuntimeItem
{
    public long InstanceId { get; set; }
    public int RetryAttempt { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string State { get; set; } = "starting";
    public long PersistedRecords { get; set; }
    public DateTimeOffset? LastPersistedAt { get; set; }
    public string? LastError { get; set; }
    public IReadOnlyList<MqTopicRuntimeItem> Topics { get; set; } = [];
}

/// <summary>配置主题规则的消费统计，速率使用最近 60 秒窗口.</summary>
public class MqTopicRuntimeItem
{
    public string Stage { get; set; } = "connecting";
    public DateTimeOffset? StageSince { get; set; }
    public int PendingPersistence { get; set; }
    public int PendingConfirmation { get; set; }
    public DateTimeOffset? LastProgressAt { get; set; }
    public IReadOnlyList<MqFailureItem> Failures { get; set; } = [];
    public string Name { get; set; } = string.Empty;
    public string MatchMode { get; set; } = "exact";
    public string State { get; set; } = "starting";
    public int MatchedTopics { get; set; }
    public long ReceivedMessages { get; set; }
    public long ReceivedBytes { get; set; }
    public long PersistedRecords { get; set; }
    public long ParseFailures { get; set; }
    public int BlockedMessages { get; set; }
    public DateTimeOffset? BlockedSince { get; set; }
    public long ConfirmedMessages { get; set; }
    public long ConfirmationFailures { get; set; }
    public double MessagesPerSecond { get; set; }
    public double RecordsPerSecond { get; set; }
    public double BytesPerSecond { get; set; }
    public DateTimeOffset? LastPersistedAt { get; set; }
    public string? LastError { get; set; }
}

/// <summary>最近阶段失败；原因只能使用安全分类，禁止消息原文与连接凭据.</summary>
public class MqFailureItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? ActualTopic { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTimeOffset At { get; set; }
    public DateTimeOffset? RecoveredAt { get; set; }
    public long Occurrences { get; set; }
}

/// <summary>进程内运行态；按实例加锁，窗口桶固定大小，不保存消息内容.</summary>
public static class MqRuntime
{
    private static readonly ConcurrentDictionary<long, Entry> Items = new();

    public static void Start(long id, IEnumerable<(string Name, string MatchMode)> topics)
    {
        var entry = new Entry();
        foreach (var topic in topics)
        {
            entry.Topics.TryAdd((topic.Name, topic.MatchMode), new TopicEntry(topic.Name, topic.MatchMode));
        }

        Items[id] = entry;
    }

    public static void Remove(long id) => Items.TryRemove(id, out _);

    internal static void RemoveExcept(IReadOnlySet<long> retainedIds)
    {
        foreach (var pair in Items)
        {
            if (!retainedIds.Contains(pair.Key))
            {
                Items.TryRemove(pair);
            }
        }
    }

    public static IReadOnlyList<MqRuntimeItem> Snapshot() => Snapshot(DateTimeOffset.UtcNow);

    public static IReadOnlyList<MqRuntimeItem> Snapshot(DateTimeOffset now)
    {
        var entries = SortedEntries();
        var items = new List<MqRuntimeItem>(entries.Length);
        foreach (var pair in entries)
        {
            items.Add(CopyInstance(pair.Key, pair.Value, now, includeTopics: true));
        }

        return items;
    }

    public static void SetState(long id, string state, string? error = null)
    {
        var entry = Items.GetOrAdd(id, _ => new Entry());
        lock (entry)
        {
            entry.State = state;
            entry.Error = error;
            if (error != null) MqFailureEvents.Publish(new(id, "", "connecting", "connection_failed", "连接、认证或主题发现失败", DateTimeOffset.UtcNow));
            foreach (var topic in entry.Topics.Values)
            {
                if (error != null) Failure(topic, "connecting", "connection_failed", "连接、认证或主题发现失败，请检查消息源配置");
                else if (state == "connected") Recover(topic, "connecting");
            }
        }
    }

    public static void RetryScheduled(long id, int attempt, DateTimeOffset next)
    {
        if (!Items.TryGetValue(id, out var entry)) return;
        lock (entry) { entry.RetryAttempt = attempt; entry.NextRetryAt = next; }
    }

    public static void RetryFinished(long id)
    {
        if (!Items.TryGetValue(id, out var entry)) return;
        lock (entry) { entry.NextRetryAt = null; }
    }

    public static bool IsHealthy(long id)
    {
        if (!Items.TryGetValue(id, out var entry)) return false;
        lock (entry)
        {
            if (entry.State != "connected" || entry.NextRetryAt != null) return false;
            foreach (var topic in entry.Topics.Values)
            {
                if (topic.Blocked.Count != 0 || topic.PersistenceError || topic.Error != null) return false;
                if (!(topic.ConnectionsAndFailuresHealthy ??= topic.Failures.Values.All(failure => failure.RecoveredAt != null)
                    && topic.States.Values.All(state => state == "connected"))) return false;
            }

            return true;
        }
    }

    public static void Connected(long id) => SetState(id, "connected");

    public static void TopicState(long id, string name, string mode, string actualTopic, string state)
        => Change(id, name, mode, (ActualTopic: actualTopic, State: state), static (topic, change) =>
        {
            var (actualTopic, state) = change;
            topic.States[actualTopic] = state;
            topic.ConnectionsAndFailuresHealthy = null;
            if (state == "error")
            {
                Failure(topic, "connecting", "connection_failed", "主题连接中断，等待客户端恢复");
                topic.Failures["connecting"].ActualTopic = actualTopic;
            }
            else if (state == "connected" && topic.States.Values.All(value => value == "connected")) Recover(topic, "connecting");
        });

    public static void Matched(long id, string name, string mode, IEnumerable<string> actualTopics)
    {
        Change(id, name, mode, actualTopics, static (topic, actualTopics) =>
        {
            topic.Matched.Clear();
            topic.Matched.UnionWith(actualTopics);
        });
    }

    public static void Received(long id, string name, string mode, string actualTopic, int bytes)
    {
        Change(id, name, mode, (ActualTopic: actualTopic, Bytes: bytes), static (topic, state) =>
        {
            var (actualTopic, bytes) = state;
            topic.Matched.Add(actualTopic);
            topic.Received++;
            topic.Bytes += bytes;
            var bucket = Bucket(topic, DateTimeOffset.UtcNow);
            bucket.Messages++;
            bucket.Bytes += bytes;
        });
    }

    public static string? ParseFailed(long id, string name, string mode, string code, string reason, string actualTopic)
    {
        if (!Items.TryGetValue(id, out var entry))
        {
            return null;
        }

        lock (entry)
        {
            if (!entry.Topics.TryGetValue((name, mode), out var topic))
            {
                return null;
            }

            Failure(topic, "parse", code, reason);
            var failure = topic.Failures["parse"];
            failure.ActualTopic = actualTopic;
            return failure.Id;
        }
    }

    public static void Decoded(long id, string name, string mode, bool failed)
        => Change(id, name, mode, failed, static (topic, failed) =>
        {
            if (failed) topic.ParseFailures++;
            else Recover(topic, "parse");
        });

    public static Guid BeginPersistence(long id, string name, string mode)
    {
        var token = Guid.NewGuid();
        Change(id, name, mode, token, static (topic, token) =>
        {
            topic.PersistenceWaits[token] = DateTimeOffset.UtcNow;
            topic.InFlight = topic.PersistenceWaits.Count;
            topic.PersistenceSince = null;
        });
        return token;
    }

    public static void EndPersistence(long id, string name, string mode, Guid token)
        => Change(id, name, mode, token, RemovePersistenceWait);

    internal static void CompletePersistence(long id, string name, string mode, Guid token, int count)
        => Change(id, name, mode, (Token: token, Count: count), static (topic, receipt) =>
        {
            var now = DateTimeOffset.UtcNow;
            RecordPersisted(topic, receipt.Count, now);
            UpdatePendingConfirmation(topic, 1, now);
            RemovePersistenceWait(topic, receipt.Token);
        });

    private static void RemovePersistenceWait(TopicEntry topic, Guid token)
    {
        topic.PersistenceWaits.Remove(token);
        topic.InFlight = topic.PersistenceWaits.Count;
        topic.PersistenceSince = null;
    }

    public static void ResetPending(long id)
    {
        if (!Items.TryGetValue(id, out var entry)) return;
        lock (entry)
        {
            foreach (var topic in entry.Topics.Values)
            {
                topic.PendingConfirmation = 0;
                topic.ConfirmationSince = null;
            }
        }
    }

    public static void Blocked(long id, string name, string mode, Guid token)
        => Change(id, name, mode, token, static (topic, token) => topic.Blocked.TryAdd(token, DateTimeOffset.UtcNow));

    public static void Unblocked(long id, string name, string mode, Guid token)
        => Change(id, name, mode, token, static (topic, token) => topic.Blocked.Remove(token));

    public static void PersistenceFailed(long id, string name, string mode, string code = "persistence_failed",
        string reason = "日志持久化失败，消息尚未确认")
        => Change(id, name, mode, (Code: code, Reason: reason), static (topic, failure) =>
        {
            topic.PersistenceError = true;
            Failure(topic, "persist", failure.Code, failure.Reason);
        });

    public static void Persisting(long id, string name, string mode, int delta)
        => Change(id, name, mode, delta, static (topic, delta) =>
        {
            if (delta > 0 && topic.InFlight == 0) topic.PersistenceSince = DateTimeOffset.UtcNow;
            topic.InFlight = Math.Max(0, topic.InFlight + delta);
            if (topic.InFlight == 0) topic.PersistenceSince = null;
        });

    public static void Persisted(long id, string name, string mode, int count)
        => Change(id, name, mode, count, static (topic, count) => RecordPersisted(topic, count, DateTimeOffset.UtcNow));

    private static void RecordPersisted(TopicEntry topic, int count, DateTimeOffset now)
    {
        topic.PersistenceError = false;
        Recover(topic, "persist", now);
        topic.LastProgressAt = now;
        topic.Persisted += count;
        topic.LastPersistedAt = now;
        Bucket(topic, now).Records += count;
    }

    public static void Persisted(long id, int count)
    {
        var entry = Items.GetOrAdd(id, _ => new Entry());
        lock (entry)
        {
            entry.LegacyPersisted += count;
            entry.LastPersistedAt = DateTimeOffset.UtcNow;
        }
    }

    public static void Confirmed(long id, string name, string mode, int count)
        => Change(id, name, mode, count, static (topic, count) =>
        {
            topic.Confirmed += count;
            topic.PendingConfirmation = Math.Max(0, topic.PendingConfirmation - count);
            if (topic.PendingConfirmation == 0) topic.ConfirmationSince = null;
            topic.LastProgressAt = DateTimeOffset.UtcNow;
            if (topic.PendingConfirmation == 0)
            {
                Recover(topic, "confirm");
                topic.Error = null;
            }
        });

    public static void ConfirmationFailed(long id, string name, string mode)
        => Change(id, name, mode, "消息确认失败，可能发生重投递", static (topic, reason) =>
        {
            topic.ConfirmationFailures++;
            topic.Error = reason;
            Failure(topic, "confirm", "confirmation_failed", reason);
        });

    public static void ConfirmationPending(long id, string name, string mode, int delta)
        => Change(id, name, mode, delta, static (topic, delta) => UpdatePendingConfirmation(topic, delta));

    private static void UpdatePendingConfirmation(TopicEntry topic, int delta, DateTimeOffset? now = null)
    {
        if (delta > 0 && topic.PendingConfirmation == 0) topic.ConfirmationSince = now ?? DateTimeOffset.UtcNow;
        topic.PendingConfirmation = Math.Max(0, topic.PendingConfirmation + delta);
        if (topic.PendingConfirmation == 0) topic.ConfirmationSince = null;
    }

    internal static Dictionary<long, MqRuntimeItem> SnapshotFor(IReadOnlySet<long> instanceIds, bool includeTopics = true)
    {
        if (instanceIds.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.UtcNow;
        if (instanceIds.Count == 1)
        {
            var id = instanceIds.First();
            return Items.TryGetValue(id, out var entry)
                ? new Dictionary<long, MqRuntimeItem> { [id] = CopyInstance(id, entry, now, includeTopics) }
                : [];
        }

        var entries = Items.ToArray();
        var result = new Dictionary<long, MqRuntimeItem>(Math.Min(instanceIds.Count, entries.Length));
        foreach (var pair in entries)
        {
            if (instanceIds.Contains(pair.Key))
            {
                result.Add(pair.Key, CopyInstance(pair.Key, pair.Value, now, includeTopics));
            }
        }

        return result;
    }

    internal static void CaptureConsumption(DateTimeOffset now, List<(MqConsumptionRecord Record, MqConsumptionDiagnostics Diagnostics)> samples)
    {
        var second = now.ToUnixTimeSeconds();
        foreach (var (id, entry) in SortedEntries())
        {
            lock (entry)
            {
                foreach (var topic in entry.Topics.Values)
                {
                    var connection = TopicConnection(entry, topic);
                    var record = new MqConsumptionRecord
                    {
                        Timestamp = now, InstanceId = id, SessionId = entry.SessionId,
                        Rule = topic.Name, MatchMode = topic.Mode,
                        State = TopicState(topic, connection, connection == "connected" && HasRecentMessages(topic, second)),
                        ReceivedMessages = topic.Received, ReceivedBytes = topic.Bytes,
                        PersistedRecords = topic.Persisted, ParseFailures = topic.ParseFailures,
                        ConfirmedMessages = topic.Confirmed, ConfirmationFailures = topic.ConfirmationFailures,
                    };
                    samples.Add((record, CopyDiagnostics(topic, connection)));
                }
            }
        }
    }

    private static KeyValuePair<long, Entry>[] SortedEntries()
    {
        // Use the dictionary snapshot before sorting. LINQ's Count and CopyTo can see different memberships.
        var entries = Items.ToArray();
        Array.Sort(entries, static (left, right) => left.Key.CompareTo(right.Key));
        return entries;
    }

    private static MqRuntimeItem CopyInstance(long id, Entry entry, DateTimeOffset now, bool includeTopics)
    {
        lock (entry)
        {
            var topics = includeTopics ? new List<MqTopicRuntimeItem>(entry.Topics.Count) : null;
            var second = now.ToUnixTimeSeconds();
            var priority = 0;
            long persistedRecords = 0;
            DateTimeOffset? lastPersistedAt = null;
            var lastError = entry.Error;
            foreach (var topic in entry.Topics.Values)
            {
                var window = ReadWindow(topic, second);
                var connection = TopicConnection(entry, topic);
                var state = TopicState(topic, connection, window.Messages > 0);
                priority = Math.Max(priority, state switch { "error" => 4, "starting" => 3, "persisting" => 2, "consuming" => 1, _ => 0 });
                persistedRecords = checked(persistedRecords + topic.Persisted);
                if (lastPersistedAt is null || topic.LastPersistedAt > lastPersistedAt)
                {
                    lastPersistedAt = topic.LastPersistedAt;
                }

                var topicError = topic.PersistenceError ? "日志持久化失败，请检查存储日志" : topic.Error;
                lastError ??= topicError;
                topics?.Add(CopyTopic(topic, connection, state, window, topicError));
            }

            if (lastPersistedAt is null || entry.LastPersistedAt > lastPersistedAt)
            {
                lastPersistedAt = entry.LastPersistedAt;
            }

            return new MqRuntimeItem
            {
                InstanceId = id, SessionId = entry.SessionId,
                RetryAttempt = entry.RetryAttempt, NextRetryAt = entry.NextRetryAt,
                State = entry.NextRetryAt > now ? "retrying" : entry.State == "connected"
                    ? priority switch { 4 => "error", 3 => "starting", 2 => "persisting", 1 => "consuming", _ => "idle" }
                    : entry.State,
                PersistedRecords = entry.LegacyPersisted + persistedRecords,
                LastPersistedAt = lastPersistedAt,
                LastError = lastError,
                Topics = topics is null ? Array.Empty<MqTopicRuntimeItem>() : topics,
            };
        }
    }

    private static void Failure(TopicEntry topic, string stage, string code, string reason)
    {
        topic.ConnectionsAndFailuresHealthy = false;
        var count = topic.Failures.TryGetValue(stage, out var previous) ? previous.Occurrences + 1 : 1;
        topic.Failures[stage] = new MqFailureItem
        {
            Stage = stage, Code = code, Reason = reason,
            At = DateTimeOffset.UtcNow, Occurrences = count,
        };
    }

    private static void Recover(TopicEntry topic, string stage, DateTimeOffset? now = null)
    {
        if (topic.Failures.TryGetValue(stage, out var failure) && failure.RecoveredAt == null)
        {
            failure.RecoveredAt = now ?? DateTimeOffset.UtcNow;
            topic.ConnectionsAndFailuresHealthy = null;
        }
    }

    private static void Change<TState>(long id, string name, string mode, TState state, Action<TopicEntry, TState> action)
    {
        if (!Items.TryGetValue(id, out var entry)) return;
        lock (entry)
        {
            if (entry.Topics.TryGetValue((name, mode), out var topic)) action(topic, state);
        }
    }

    private static DateTimeOffset? Earliest(Dictionary<Guid, DateTimeOffset>.ValueCollection times)
    {
        DateTimeOffset? earliest = null;
        foreach (var time in times)
        {
            if (earliest is null || time < earliest)
            {
                earliest = time;
            }
        }

        return earliest;
    }

    private static WindowBucket Bucket(TopicEntry topic, DateTimeOffset now)
    {
        var second = now.ToUnixTimeSeconds();
        var bucket = topic.Window[(int)(second % 60)];
        if (bucket.Second != second)
        {
            bucket.Second = second;
            bucket.Messages = bucket.Bytes = bucket.Records = 0;
        }

        return bucket;
    }

    private static (long Messages, long Records, long Bytes) ReadWindow(TopicEntry topic, long second)
    {
        var cutoff = second - 60;
        long messages = 0;
        long records = 0;
        long bytes = 0;
        foreach (var bucket in topic.Window)
        {
            if (bucket.Second > cutoff && bucket.Second <= second)
            {
                checked
                {
                    messages += bucket.Messages;
                    records += bucket.Records;
                    bytes += bucket.Bytes;
                }
            }
        }

        return (messages, records, bytes);
    }

    private static string TopicConnection(Entry entry, TopicEntry topic)
    {
        if (entry.State != "connected" || topic.States.Count == 0)
        {
            return entry.State;
        }

        return topic.States.Values.Any(state => state == "error") ? "error"
            : topic.States.Values.Any(state => state == "starting") ? "starting" : "connected";
    }

    private static string TopicState(TopicEntry topic, string connection, bool recentMessages)
        => topic.Blocked.Count > 0 || topic.Failures.Values.Any(failure => failure.RecoveredAt == null) || topic.PersistenceError
            ? "error"
            : connection == "connected" ? topic.InFlight > 0 ? "persisting" : recentMessages ? "consuming" : "idle" : connection;

    private static bool HasRecentMessages(TopicEntry topic, long second)
    {
        var cutoff = second - 60;
        foreach (var bucket in topic.Window)
        {
            if (bucket.Messages > 0 && bucket.Second > cutoff && bucket.Second <= second)
            {
                return true;
            }
        }

        return false;
    }

    private static MqConsumptionDiagnostics CopyDiagnostics(TopicEntry topic, string connection)
    {
        var blockedSince = Earliest(topic.Blocked.Values);

        var stage = topic.InFlight > 0 || topic.PersistenceError ? "persist"
            : topic.PendingConfirmation > 0 || topic.Error != null ? "confirm"
            : topic.Blocked.Count > 0 ? "parse" : connection is "starting" or "error" ? "connecting" : "receive";
        // Tracked waits invalidate this value; snapshot and sampling reads share the recomputed timestamp.
        var stageSince = topic.InFlight > 0 ? (topic.PersistenceSince ??= Earliest(topic.PersistenceWaits.Values))
            : topic.PendingConfirmation > 0 ? topic.ConfirmationSince : blockedSince;
        IReadOnlyList<MqFailureItem> failures = topic.Failures.Count == 0
            ? Array.Empty<MqFailureItem>()
            : topic.Failures.Values
                .Select(failure => new MqFailureItem
                {
                    Id = failure.Id, ActualTopic = failure.ActualTopic, Stage = failure.Stage, Code = failure.Code,
                    Reason = failure.Reason, At = failure.At, RecoveredAt = failure.RecoveredAt, Occurrences = failure.Occurrences,
                })
                .OrderByDescending(failure => failure.At)
                .ToList();
        return new(stage, stageSince, topic.InFlight, topic.PendingConfirmation, topic.LastProgressAt,
            failures, topic.Blocked.Count, blockedSince);
    }

    private static MqTopicRuntimeItem CopyTopic(TopicEntry topic, string connection, string state,
        (long Messages, long Records, long Bytes) window, string? error)
    {
        var diagnostics = CopyDiagnostics(topic, connection);
        return new MqTopicRuntimeItem
        {
            Stage = diagnostics.Stage, StageSince = diagnostics.StageSince,
            PendingPersistence = diagnostics.PendingPersistence, PendingConfirmation = diagnostics.PendingConfirmation,
            LastProgressAt = diagnostics.LastProgressAt, Failures = diagnostics.Failures,
            Name = topic.Name, MatchMode = topic.Mode,
            State = state,
            MatchedTopics = topic.Matched.Count,
            ReceivedMessages = topic.Received, ReceivedBytes = topic.Bytes,
            PersistedRecords = topic.Persisted, ParseFailures = topic.ParseFailures,
            BlockedMessages = diagnostics.BlockedMessages, BlockedSince = diagnostics.BlockedSince,
            ConfirmedMessages = topic.Confirmed,
            ConfirmationFailures = topic.ConfirmationFailures,
            MessagesPerSecond = window.Messages / 60d,
            RecordsPerSecond = window.Records / 60d,
            BytesPerSecond = window.Bytes / 60d,
            LastPersistedAt = topic.LastPersistedAt, LastError = error,
        };
    }

    private sealed class Entry
    {
        public int RetryAttempt;
        public DateTimeOffset? NextRetryAt;
        public string SessionId { get; } = Guid.NewGuid().ToString("N");
        public string State { get; set; } = "starting";
        public string? Error { get; set; }
        public long LegacyPersisted { get; set; }
        public DateTimeOffset? LastPersistedAt { get; set; }
        public Dictionary<(string Name, string Mode), TopicEntry> Topics { get; } = new();
    }

    private sealed class TopicEntry(string name, string mode)
    {
        public string Name { get; } = name;
        public string Mode { get; } = mode;
        public HashSet<string> Matched { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> States { get; } = new(StringComparer.Ordinal);
        public WindowBucket[] Window { get; } = Enumerable.Range(0, 60).Select(_ => new WindowBucket()).ToArray();
        public long Received, Bytes, Persisted, ParseFailures, Confirmed, ConfirmationFailures;
        public Dictionary<Guid, DateTimeOffset> Blocked { get; } = new();
        public Dictionary<Guid, DateTimeOffset> PersistenceWaits { get; } = new();
        public int InFlight;
        public int PendingConfirmation;
        public DateTimeOffset? PersistenceSince, ConfirmationSince, LastProgressAt;
        public Dictionary<string, MqFailureItem> Failures { get; } = new(StringComparer.Ordinal);
        public bool? ConnectionsAndFailuresHealthy;
        public bool PersistenceError;
        public DateTimeOffset? LastPersistedAt;
        public string? Error;
    }

    private sealed class WindowBucket
    {
        public long Second, Messages, Bytes, Records;
    }
}
