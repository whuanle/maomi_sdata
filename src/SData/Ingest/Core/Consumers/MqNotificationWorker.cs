using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
    private const int SuppressionBatchSize = 32;
    private const int StateCapacityLimit = 4096;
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
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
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

        var suppressions = new Queue<SuppressedDelivery>();
        var capacity = new StateCapacity();
        Exception? firstFailure = null;
        try
        {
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
                if (suppressions.Count == SuppressionBatchSize
                    || suppressions.Any(item => item.Delivery.Key == delivery.Key))
                {
                    canContinue = await FlushSuppressionsAsync();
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

                canContinue = await TryDeliverAsync(instance, delivery, suppressions);
            }

            if (canContinue)
            {
                await FlushSuppressionsAsync();
            }

            if (firstFailure is not null)
            {
                logger.LogWarning(firstFailure, "消费告警部分处理失败，待下一轮处理的渠道任务 {PendingCount}", _pending.Count);
            }
        }
        finally
        {
            foreach (var item in suppressions)
            {
                if (!item.Delivery.Handled)
                {
                    _pending.Enqueue(item.Delivery);
                }
            }

            Volatile.Write(ref _running, 0);
        }

        async Task<bool> TryDeliverAsync(MqInstanceOptions instance, PendingDelivery delivery, Queue<SuppressedDelivery>? batch)
        {
            try
            {
                await DeliverAsync(instance, delivery, batch, capacity, token);
                return true;
            }
            catch (Exception exception)
            {
                if (!delivery.Handled)
                {
                    _pending.Enqueue(delivery);
                }

                if (exception is OperationCanceledException && token.IsCancellationRequested)
                {
                    throw;
                }

                firstFailure ??= exception;
                return !IsDatabaseBusy(exception);
            }
        }

        async Task<bool> FlushSuppressionsAsync()
        {
            if (suppressions.Count == 0)
            {
                return true;
            }

            try
            {
                await CommitSuppressionsAsync(suppressions, token);
                return true;
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                firstFailure ??= exception;
                if (IsDatabaseBusy(exception))
                {
                    return false;
                }
            }

            // A failed transaction leaves every suppression available for single-channel processing.
            while (suppressions.TryDequeue(out var item))
            {
                if (!item.Delivery.Handled && !await TryDeliverAsync(item.Instance, item.Delivery, null))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static bool IsDatabaseBusy(Exception exception)
        => (exception is DbUpdateException ? exception.InnerException : exception) is SqliteException
            { SqliteErrorCode: 5 or 6 }; // SQLITE_BUSY / SQLITE_LOCKED

    private async Task CommitSuppressionsAsync(Queue<SuppressedDelivery> batch, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        foreach (var item in batch)
        {
            db.MqNotificationStates.Attach(item.State);
            item.State.SuppressedCount += item.Delivery.Failure.Count;
            item.State.LastFailureId = item.Delivery.Failure.Code;
        }

        // EF Core wraps the updates in a transaction when the batch has multiple statements.
        await db.SaveChangesAsync(token);
        foreach (var item in batch)
        {
            item.Delivery.Handled = true;
            PublishSuppressed(item.Delivery, item.State);
        }

        batch.Clear();
    }

    private async Task DeliverAsync(MqInstanceOptions instance, PendingDelivery delivery,
        Queue<SuppressedDelivery>? suppressions, StateCapacity capacity, CancellationToken token)
    {
        var (failure, channel, channelId) = delivery;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        var target = await db.MqNotificationStates
            .Where(state => state.InstanceId == instance.Id && state.Topic == failure.Topic && state.ChannelId == channelId)
            .DefaultIfEmpty()
            .Select(state => new
            {
                State = state,
                ChannelEnabled = db.NotificationChannels.Any(channel => channel.Id == channelId && channel.Enabled),
            })
            .SingleAsync(token);
        var state = target.State;
        var creating = state is null;
        if (state == null)
        {
            if (!await capacity.CanCreateAsync(db, token))
            {
                MqNotificationRuntime.Publish(instance.Id, failure.Topic, channel, null, 0, "capacity");
                return;
            }
            state = new MqNotificationStateEntity { Id = ids.GetLongId(), InstanceId = instance.Id, Topic = failure.Topic, ChannelId = channelId };
            db.MqNotificationStates.Add(state);
        }
        if (!target.ChannelEnabled)
        {
            state.DeliveryStatus = "disabled";
            await SaveReservationAsync(db, delivery, capacity, creating, token);
            MqNotificationRuntime.Publish(instance.Id, failure.Topic, channel, state.SuppressedUntil, state.SuppressedCount, "disabled");
            return;
        }
        var now = DateTimeOffset.UtcNow;
        if (suppressions != null && now < state.SuppressedUntil)
        {
            suppressions.Enqueue(new(instance, delivery, state));
            return;
        }

        var suppressed = state.SuppressedCount;
        var send = Reserve(state, now, Math.Clamp(instance.AlertCooldownMinutes, 1, 1440), failure.Count);
        state.LastFailureId = failure.Code;
        await SaveReservationAsync(db, delivery, capacity, creating, token);
        if (!send)
        {
            PublishSuppressed(delivery, state);
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var sender = scope.ServiceProvider.GetRequiredService<INotificationSender>();
            var result = await sender.SendAsync(channelId, new NotificationMessage
            {
                Title = "SData 消费失败：" + instance.Name,
                Body = $"实例：{instance.Name}\n队列/主题：{(failure.Topic.Length == 0 ? "实例连接" : failure.Topic)}\n阶段：{failure.Stage}\n原因：{failure.Reason}\n时间：{failure.At:O}\n本批失败：{failure.Count}；上个窗口抑制：{suppressed}\n失败消息保持未确认并按配置退避重试；完整解析和落库前不会推进消费位置。",
                Level = "error", Time = failure.At, Link = "/log-consumption",
            }, deadline.Token);
            state.DeliveryStatus = result.Success ? "sent" : "failed";
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            PublishUnknown();
            throw;
        }
        catch (OperationCanceledException) { state.DeliveryStatus = "timeout"; }
        catch (Exception) when (!token.IsCancellationRequested) { state.DeliveryStatus = "failed"; }
        state.SuppressedCount = Math.Max(0, failure.Count - 1);
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch
        {
            PublishUnknown();
            throw;
        }

        MqNotificationRuntime.Publish(instance.Id, failure.Topic, channel, state.SuppressedUntil, state.SuppressedCount, state.DeliveryStatus);

        void PublishUnknown() => MqNotificationRuntime.Publish(instance.Id, failure.Topic, channel,
            state.SuppressedUntil, suppressed, "unknown");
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

    private static void PublishSuppressed(PendingDelivery delivery, MqNotificationStateEntity state)
    {
        var status = state.DeliveryStatus == "sending" ? "unknown" : state.DeliveryStatus;
        MqNotificationRuntime.Publish(delivery.Failure.InstanceId, delivery.Failure.Topic, delivery.Channel,
            state.SuppressedUntil, state.SuppressedCount, status);
    }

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

    private sealed record SuppressedDelivery(MqInstanceOptions Instance, PendingDelivery Delivery, MqNotificationStateEntity State);
}
