using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SData.Database;
using SData.Database.Entities;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Settings;

namespace SData.Ingest.Consumers;

/// <summary>串行有界投递，先持久预留冷却窗口，发送失败也不绕过预算.</summary>
public class MqNotificationWorker(IServiceScopeFactory scopes, ISystemSettingsProvider settings,
    IIdProvider ids, ILogger<MqNotificationWorker> logger) : BackgroundService
{
    private const int BatchSize = 100;
    private const int StateUpdateBatchSize = 32;
    private const int StateCapacityLimit = 4096;
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(2);
    private static readonly ConditionalWeakTable<IModel, Func<DatabaseContext, long, string, long, CancellationToken, Task<DeliveryTarget>>> DeliveryQueries = new();
    private readonly Queue<PendingDelivery> _pending = new();
    private int _running;

    public static bool Reserve(MqNotificationStateEntity state, DateTimeOffset now, int minutes, long count)
    {
        if (now < state.SuppressedUntil)
        {
            state.SuppressedCount += count;
            return false;
        }

        state.SuppressedUntil = now.AddMinutes(minutes);
        state.LastAttemptAt = now;
        state.DeliveryStatus = "sending";
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            foreach (var state in await db.MqNotificationStates.AsNoTracking().Take(StateCapacityLimit).ToListAsync(stoppingToken))
                MqNotificationRuntime.Publish(state.InstanceId, state.Topic, state.ChannelId.ToString(), state.SuppressedUntil, state.SuppressedCount, state.DeliveryStatus == "sending" ? "unknown" : state.DeliveryStatus);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception exception) { logger.LogWarning(exception, "消费告警状态加载失败，后台继续重试"); }
        using var timer = new PeriodicTimer(TickInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogWarning(exception, "消费告警处理失败，本轮不阻塞消费"); }
        }
    }

    public async Task RunOnceAsync(CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return;
        }

        var updates = new Queue<DeferredStateUpdate>();
        long batchStarted = 0;
        var capacity = new StateCapacity();
        AsyncServiceScope? runScope = null;
        Exception? firstFailure = null;
        try
        {
            if (_pending.Count == 0 && !MqFailureEvents.HasPending)
            {
                return;
            }

            var instances = settings.GetMqInstances().Where(instance => instance.AlertsEnabled && instance.Enabled)
                .ToDictionary(instance => instance.Id);
            foreach (var failure in MqFailureEvents.Drain(Math.Max(0, BatchSize - _pending.Count)))
            {
                if (!instances.TryGetValue(failure.InstanceId, out var instance))
                {
                    continue;
                }

                foreach (var channel in instance.NotificationChannelIds.Distinct())
                {
                    if (long.TryParse(channel, out var channelId))
                    {
                        _pending.Enqueue(new(failure, channel, channelId));
                    }
                }
            }

            var canContinue = true;
            for (var remaining = _pending.Count; remaining > 0 && canContinue; remaining--)
            {
                token.ThrowIfCancellationRequested();
                var delivery = _pending.Peek();
                if (updates.Count != 0 && (updates.Count == StateUpdateBatchSize
                    || Stopwatch.GetElapsedTime(batchStarted) >= TickInterval
                    || updates.Any(item => item.Delivery.Key == delivery.Key)))
                {
                    canContinue = await FlushStateUpdatesAsync();
                    if (!canContinue)
                    {
                        break;
                    }
                }

                _pending.Dequeue();
                if (!instances.TryGetValue(delivery.Failure.InstanceId, out var instance)
                    || !instance.NotificationChannelIds.Contains(delivery.Channel, StringComparer.Ordinal))
                {
                    continue;
                }

                var startNewBatch = updates.Count == 0;
                canContinue = await TryDeliverAsync(instance, delivery, updates);
                if (startNewBatch && updates.Count != 0)
                {
                    batchStarted = Stopwatch.GetTimestamp();
                }
            }

            if (canContinue)
            {
                await FlushStateUpdatesAsync();
            }

            if (firstFailure is not null)
            {
                logger.LogWarning(firstFailure, "消费告警部分处理失败，待下一轮处理的渠道任务 {PendingCount}", _pending.Count);
            }
        }
        finally
        {
            foreach (var item in updates)
            {
                if (item.Committed)
                {
                    continue;
                }

                if (item.Outcome != null)
                {
                    PublishUnknown(item.Delivery, item.State, item.PreviousSuppressedCount);
                }
                else
                {
                    _pending.Enqueue(item.Delivery);
                }
            }

            try
            {
                await DiscardRunScopeAsync();
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        }

        IServiceProvider GetRunServices() => (runScope ??= scopes.CreateAsyncScope()).ServiceProvider;

        async ValueTask DiscardRunScopeAsync()
        {
            if (runScope is { } scope)
            {
                runScope = null;
                await scope.DisposeAsync();
            }
        }

        async Task CommitUpdatesAsync(IEnumerable<DeferredStateUpdate> batch)
        {
            var db = GetRunServices().GetRequiredService<DatabaseContext>();
            await CommitStateUpdatesAsync(db, batch, token);
            db.ChangeTracker.Clear();
        }

        async Task<bool> TryDeliverAsync(MqInstanceOptions instance, PendingDelivery delivery, Queue<DeferredStateUpdate>? batch)
        {
            try
            {
                var services = GetRunServices();
                var db = services.GetRequiredService<DatabaseContext>();
                if (await DeliverAsync(instance, delivery, batch, capacity, db, services, token))
                {
                    db.ChangeTracker.Clear();
                }
                else
                {
                    await DiscardRunScopeAsync();
                }
                return true;
            }
            catch (Exception exception)
            {
                if (!delivery.Handled)
                {
                    _pending.Enqueue(delivery);
                }

                await DiscardRunScopeAsync();
                if (exception is OperationCanceledException && token.IsCancellationRequested)
                {
                    throw;
                }

                firstFailure ??= exception;
                return !IsDatabaseBusy(exception);
            }
        }

        async Task<bool> FlushStateUpdatesAsync()
        {
            if (updates.Count == 0)
            {
                return true;
            }

            try
            {
                await CommitUpdatesAsync(updates);
                updates.Clear();
                return true;
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                await DiscardRunScopeAsync();
                firstFailure ??= exception;
                if (IsDatabaseBusy(exception))
                {
                    return false;
                }
            }

            // Retry rolled-back suppressions normally and retry outcomes as metadata writes only.
            while (updates.TryDequeue(out var item))
            {
                if (item.Committed)
                {
                    continue;
                }

                var canContinue = item.Outcome is null
                    ? await TryDeliverAsync(item.Instance, item.Delivery, null)
                    : await TryWriteOutcomeAsync(item);
                if (!canContinue)
                {
                    return false;
                }
            }

            return true;
        }

        async Task<bool> TryWriteOutcomeAsync(DeferredStateUpdate item)
        {
            try
            {
                await CommitUpdatesAsync([item]);
                return true;
            }
            catch (Exception exception)
            {
                if (!item.Committed)
                {
                    PublishUnknown(item.Delivery, item.State, item.PreviousSuppressedCount);
                }

                await DiscardRunScopeAsync();
                if (exception is OperationCanceledException && token.IsCancellationRequested)
                {
                    throw;
                }

                firstFailure ??= exception;
                return !IsDatabaseBusy(exception);
            }
        }
    }

    private static bool IsDatabaseBusy(Exception exception)
        => (exception is DbUpdateException ? exception.InnerException : exception) is SqliteException
            { SqliteErrorCode: 5 or 6 }; // SQLITE_BUSY / SQLITE_LOCKED

    private static async Task CommitStateUpdatesAsync(DatabaseContext db, IEnumerable<DeferredStateUpdate> batch,
        CancellationToken token)
    {
        foreach (var item in batch)
        {
            var entry = db.MqNotificationStates.Attach(item.State);
            if (item.Outcome is null)
            {
                item.State.SuppressedCount += item.Delivery.Failure.Count;
                item.State.LastFailureId = item.Delivery.Failure.Code;
            }
            else
            {
                SetOutcome(item.Delivery, item.State, item.Outcome);
                // The same entity may already hold these values after a rolled-back batch.
                entry.Property(state => state.DeliveryStatus).IsModified = true;
                entry.Property(state => state.SuppressedCount).IsModified = true;
            }
        }

        await db.SaveChangesAsync(token);
        foreach (var item in batch)
        {
            item.Committed = true;
            item.Delivery.Handled = true;
        }

        foreach (var item in batch)
        {
            PublishState(item.Delivery, item.State);
        }
    }

    private async Task<bool> DeliverAsync(MqInstanceOptions instance, PendingDelivery delivery,
        Queue<DeferredStateUpdate>? updates, StateCapacity capacity, DatabaseContext db, IServiceProvider services,
        CancellationToken token)
    {
        var (failure, channel, channelId) = delivery;
        // EF Core binds a compiled query to the model it first executes against.
        var query = DeliveryQueries.GetValue(db.Model, static _ => EF.CompileAsyncQuery(
            (DatabaseContext database, long instanceId, string topic, long targetChannelId, CancellationToken _) =>
                database.MqNotificationStates
                    .Where(state => state.InstanceId == instanceId && state.Topic == topic && state.ChannelId == targetChannelId)
                    .DefaultIfEmpty()
                    .Select(state => new DeliveryTarget(state,
                        database.NotificationChannels.Any(channel => channel.Id == targetChannelId && channel.Enabled)))
                    .Single()));
        var target = await query(db, instance.Id, failure.Topic, channelId, token);
        var state = target.State;
        var creating = state is null;
        if (state == null)
        {
            if (!await capacity.CanCreateAsync(db, token))
            {
                MqNotificationRuntime.Publish(instance.Id, failure.Topic, channel, null, 0, "capacity");
                return true;
            }
            state = new MqNotificationStateEntity { Id = ids.GetLongId(), InstanceId = instance.Id, Topic = failure.Topic, ChannelId = channelId };
            db.MqNotificationStates.Add(state);
        }
        if (!target.ChannelEnabled)
        {
            state.DeliveryStatus = "disabled";
            await SaveReservationAsync(db, delivery, capacity, creating, token);
            MqNotificationRuntime.Publish(instance.Id, failure.Topic, channel, state.SuppressedUntil, state.SuppressedCount, "disabled");
            return true;
        }
        var now = DateTimeOffset.UtcNow;
        if (updates != null && now < state.SuppressedUntil)
        {
            updates.Enqueue(new(instance, delivery, state));
            return true;
        }

        var suppressed = state.SuppressedCount;
        var send = Reserve(state, now, Math.Clamp(instance.AlertCooldownMinutes, 1, 1440), failure.Count);
        state.LastFailureId = failure.Code;
        await SaveReservationAsync(db, delivery, capacity, creating, token);
        if (!send)
        {
            PublishState(delivery, state);
            return true;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        string outcome;
        var reuseScope = true;
        try
        {
            var sender = services.GetRequiredService<INotificationSender>();
            var result = await sender.SendAsync(channelId, new NotificationMessage
            {
                Title = "SData 消费失败：" + instance.Name,
                Body = $"实例：{instance.Name}\n队列/主题：{(failure.Topic.Length == 0 ? "实例连接" : failure.Topic)}\n阶段：{failure.Stage}\n原因：{failure.Reason}\n时间：{failure.At:O}\n本批失败：{failure.Count}；上个窗口抑制：{suppressed}\n失败消息保持未确认并按配置退避重试；完整解析和落库前不会推进消费位置。",
                Level = "error", Time = failure.At, Link = "/log-consumption",
            }, deadline.Token);
            outcome = result.Success ? "sent" : "failed";
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            PublishUnknown(delivery, state, suppressed);
            throw;
        }
        catch (OperationCanceledException)
        {
            outcome = "timeout";
            reuseScope = false;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            outcome = "failed";
            reuseScope = false;
        }

        if (updates != null)
        {
            updates.Enqueue(new(instance, delivery, state, outcome));
            return reuseScope;
        }

        SetOutcome(delivery, state, outcome);
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch
        {
            PublishUnknown(delivery, state, suppressed);
            throw;
        }

        PublishState(delivery, state);
        return reuseScope;
    }

    private static async Task SaveReservationAsync(DatabaseContext db, PendingDelivery delivery, StateCapacity capacity,
        bool creating, CancellationToken token)
    {
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch when (creating)
        {
            capacity.Invalidate();
            throw;
        }

        if (creating)
        {
            capacity.RecordCreated();
        }

        delivery.Handled = true;
    }

    private static void SetOutcome(PendingDelivery delivery, MqNotificationStateEntity state, string outcome)
    {
        state.DeliveryStatus = outcome;
        state.SuppressedCount = Math.Max(0, delivery.Failure.Count - 1);
    }

    private static void PublishUnknown(PendingDelivery delivery, MqNotificationStateEntity state, long suppressed)
        => MqNotificationRuntime.Publish(delivery.Failure.InstanceId, delivery.Failure.Topic, delivery.Channel,
            state.SuppressedUntil, suppressed, "unknown");

    private static void PublishState(PendingDelivery delivery, MqNotificationStateEntity state)
    {
        var status = state.DeliveryStatus == "sending" ? "unknown" : state.DeliveryStatus;
        MqNotificationRuntime.Publish(delivery.Failure.InstanceId, delivery.Failure.Topic, delivery.Channel,
            state.SuppressedUntil, state.SuppressedCount, status);
    }

    private sealed record DeliveryTarget(MqNotificationStateEntity? State, bool ChannelEnabled);

    private sealed record PendingDelivery(MqFailureEvent Failure, string Channel, long ChannelId)
    {
        public (long InstanceId, string Topic, long ChannelId) Key => (Failure.InstanceId, Failure.Topic, ChannelId);

        public bool Handled { get; set; }
    }

    // The hosted worker is the only state creator. Each serial run starts with a fresh count.
    private sealed class StateCapacity
    {
        private int? _remaining;

        public async ValueTask<bool> CanCreateAsync(DatabaseContext db, CancellationToken token)
        {
            _remaining ??= StateCapacityLimit - await db.MqNotificationStates.CountAsync(token);
            return _remaining > 0;
        }

        public void RecordCreated() => _remaining--;

        public void Invalidate() => _remaining = null;
    }

    private sealed record DeferredStateUpdate(MqInstanceOptions Instance, PendingDelivery Delivery,
        MqNotificationStateEntity State, string? Outcome = null)
    {
        public long PreviousSuppressedCount { get; } = State.SuppressedCount;

        public bool Committed { get; set; }
    }
}
