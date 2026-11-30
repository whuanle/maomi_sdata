using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Database.Entities;
using SData.Database.Sqlite;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Ingest.Consumers;
using SData.Settings;
using SData.Settings.Services;
using Xunit;

namespace SData.Ingest.Tests;

[Collection("mq-runtime")]
public class MqRetryNotificationTests
{
    [Fact]
    public void FailureEventsDrainOldestKeysFirstWhileMergingAtCapacity()
    {
        const int capacity = 2048;
        const long id = 8_700_000_000_000_000_520;
        var now = DateTimeOffset.UtcNow;
        MqFailureEvents.Drain(capacity);
        try
        {
            for (var index = 0; index < capacity; index++)
            {
                Assert.True(MqFailureEvents.TryPublish(new(id, $"old:{index}", "parse", "initial", "fixture", now)));
            }

            var newcomer = new MqFailureEvent(id, "new", "parse", "new", "fixture", now);
            Assert.False(MqFailureEvents.TryPublish(newcomer));
            var latest = new MqFailureEvent(id, "old:1", "persist", "updated", "new detail", now.AddSeconds(1), 5);
            Assert.True(MqFailureEvents.TryPublish(latest));
            Assert.Empty(MqFailureEvents.Drain(0));
            Assert.Equal("old:0", Assert.Single(MqFailureEvents.Drain(1)).Topic);

            Assert.True(MqFailureEvents.TryPublish(newcomer));
            Assert.Equal(latest with { Count = 6 }, Assert.Single(MqFailureEvents.Drain(1)));
            var remaining = MqFailureEvents.Drain(capacity);
            Assert.Equal(Enumerable.Range(2, capacity - 2).Select(index => $"old:{index}").Append("new"),
                remaining.Select(item => item.Topic));
            Assert.Empty(MqFailureEvents.Drain());
        }
        finally
        {
            MqFailureEvents.Drain(capacity);
        }
    }

    [Fact]
    public void BackoffCapsAndRemainsAtFixedMaximum()
        => Assert.Equal(new[] { 5, 10, 20, 40, 60, 60, 60, 60 },
            Enumerable.Range(1, 8).Select(attempt => MqRetry.DelaySeconds(attempt)));

    [Fact]
    public async Task CancelledRetryPreservesBackoffAndStableRecoveryResetsIt()
    {
        var id = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var instance = new MqInstanceOptions { Id = id };
        MqRuntime.Start(id, [("logs", "exact")]);
        try
        {
            using var stop = new CancellationTokenSource();
            var pending = MqRetry.WaitAsync(instance, stop.Token);
            var before = MqRuntime.Snapshot().Single(x => x.InstanceId == id);
            Assert.Equal("retrying", before.State);
            Assert.Equal(1, before.RetryAttempt);
            Assert.NotNull(before.NextRetryAt);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Null(MqRuntime.Snapshot().Single(x => x.InstanceId == id).NextRetryAt);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MqRetry.WaitAsync(instance, stop.Token));
            Assert.Equal(2, MqRuntime.Snapshot().Single(x => x.InstanceId == id).RetryAttempt);
            MqRuntime.Connected(id);
            var now = DateTimeOffset.UtcNow;
            MqRetry.Progress(id, now);
            MqRetry.Progress(id, now.AddSeconds(61));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MqRetry.WaitAsync(instance, stop.Token));
            Assert.Equal(1, MqRuntime.Snapshot().Single(x => x.InstanceId == id).RetryAttempt);
        }
        finally
        {
            MqRetry.Remove(id);
            MqRuntime.Remove(id);
        }
    }

    [Fact]
    public async Task CrossTopicFailureRestartsTheRecoveryWindowAndNewRetriesCountAgain()
    {
        const long id = 8_700_000_000_000_000_521;
        var logs = new MqTopicOptions { Name = "logs" };
        var other = new MqTopicOptions { Name = "other" };
        var instance = new MqInstanceOptions { Id = id, Topics = [logs, other] };
        var now = DateTimeOffset.UtcNow;
        MqRuntime.Start(id, [(logs.Name, logs.MatchMode), (other.Name, other.MatchMode)]);
        MqRuntime.Connected(id);
        try
        {
            Assert.Equal(1, await RetryOnce());
            MqRetry.Progress(id, now);

            MqRuntime.ConfirmationPending(id, other.Name, other.MatchMode, 1);
            MqRuntime.ConfirmationFailed(id, other.Name, other.MatchMode);
            MqConsumerSupport.Confirmed(instance, logs);
            Assert.False(MqRuntime.IsHealthy(id));
            MqRuntime.Confirmed(id, other.Name, other.MatchMode, 1);

            MqRetry.Progress(id, now.AddMinutes(1));
            Assert.Equal(2, await RetryOnce());

            MqRetry.Progress(id, now.AddMinutes(2));
            MqRetry.Progress(id, now.AddMinutes(3));
            MqConsumerSupport.Confirmed(instance, logs);
            Assert.Equal(1, await RetryOnce());

            MqRetry.Progress(id, now.AddMinutes(4));
            MqRetry.Progress(id, now.AddMinutes(4).AddSeconds(59));
            Assert.Equal(2, await RetryOnce());
        }
        finally
        {
            MqRetry.Remove(id);
            MqRuntime.Remove(id);
        }

        async Task<int> RetryOnce()
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MqRetry.WaitAsync(instance, new CancellationToken(true)));
            var status = MqRuntime.Snapshot().Single(item => item.InstanceId == id);
            Assert.Null(status.NextRetryAt);
            return status.RetryAttempt;
        }
    }

    [Fact]
    public void RetryHealthChecksAllTopicsAndUnrecoveredFailures()
    {
        const long id = 8_700_000_000_000_000_522;
        var blocked = Guid.NewGuid();
        MqRuntime.Start(id, [("logs", "exact"), ("other-", "prefix")]);
        try
        {
            Assert.False(MqRuntime.IsHealthy(id));
            MqRuntime.Connected(id);
            MqRuntime.TopicState(id, "other-", "prefix", "other-a", "starting");
            MqRuntime.TopicState(id, "other-", "prefix", "other-b", "connected");
            Assert.False(MqRuntime.IsHealthy(id));
            MqRuntime.TopicState(id, "other-", "prefix", "other-a", "connected");
            Assert.True(MqRuntime.IsHealthy(id));

            MqRuntime.ParseFailed(id, "other-", "prefix", "invalid", "invalid", "other-a");
            Assert.False(MqRuntime.IsHealthy(id));
            MqRuntime.Decoded(id, "other-", "prefix", failed: false);
            Assert.True(MqRuntime.IsHealthy(id));
            MqRuntime.Blocked(id, "logs", "exact", blocked);
            Assert.False(MqRuntime.IsHealthy(id));
            MqRuntime.Unblocked(id, "logs", "exact", blocked);
            Assert.True(MqRuntime.IsHealthy(id));

            MqRuntime.RetryScheduled(id, 1, DateTimeOffset.UtcNow.AddSeconds(5));
            Assert.False(MqRuntime.IsHealthy(id));
            MqRuntime.RetryFinished(id);
            Assert.True(MqRuntime.IsHealthy(id));
        }
        finally { MqRuntime.Remove(id); }
    }

    [Fact]
    public void ReserveCountsEveryFailureWithinWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new MqNotificationStateEntity();
        Assert.True(MqNotificationWorker.Reserve(state, now, 10, 1));
        Assert.False(MqNotificationWorker.Reserve(state, now.AddSeconds(1), 10, 25));
        Assert.Equal(25, state.SuppressedCount);
        Assert.True(MqNotificationWorker.Reserve(state, now.AddMinutes(10), 10, 1));
    }

    [Fact]
    public async Task QueueCooldownSurvivesWorkerRestartAndStageChanges()
    {
        var id = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var path = Path.Combine(Path.GetTempPath(), "mq-notifications-" + Guid.NewGuid().ToString("N") + ".db");
        var settings = new Settings(id);
        var sender = new Sender();
        using var services = new ServiceCollection()
            .AddDbContext<DatabaseContext>(builder => builder.UseSqlite("Data Source=" + path))
            .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.EnsureCreatedAsync();
            db.NotificationChannels.Add(new NotificationChannelEntity
            {
                Id = 1, Enabled = true, Name = "fake", Type = "webhook", ProtectedConfig = "unused",
            });
            await db.SaveChangesAsync();
        }
        MqNotificationWorker Worker() => new(services.GetRequiredService<IServiceScopeFactory>(),
            settings, new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);
        MqFailureEvents.Publish(new(id, "logs-a", "parse", "json_invalid", "JSON 格式错误", DateTimeOffset.UtcNow));
        using (var worker = Worker()) await worker.RunOnceAsync(default);
        Assert.Single(sender.Messages);
        // A failed delivery still consumes this window; restarting does not reopen it.
        MqFailureEvents.Publish(new(id, "logs-a", "confirm", "confirmation_failed", "确认失败", DateTimeOffset.UtcNow, 20));
        using (var worker = Worker()) await worker.RunOnceAsync(default);
        Assert.Single(sender.Messages);
        MqFailureEvents.Publish(new(id, "logs-b", "parse", "json_invalid", "JSON 格式错误", DateTimeOffset.UtcNow));
        using (var worker = Worker()) await worker.RunOnceAsync(default);
        Assert.Equal(2, sender.Messages.Count);
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var state = await db.MqNotificationStates.SingleAsync(x => x.InstanceId == id && x.Topic == "logs-a");
            Assert.Equal(20, state.SuppressedCount);
            Assert.Equal("failed", state.DeliveryStatus);
            // Expire the window: the next failure carries the suppressed summary.
            state.SuppressedUntil = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        MqFailureEvents.Publish(new(id, "logs-a", "parse", "json_invalid", "JSON 格式错误", DateTimeOffset.UtcNow));
        using (var worker = Worker()) await worker.RunOnceAsync(default);
        Assert.Equal(3, sender.Messages.Count);
        Assert.Contains("20", sender.Messages.Last().Body);
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var channel = await db.NotificationChannels.SingleAsync();
            channel.Enabled = false;
            await db.SaveChangesAsync();
        }
        MqFailureEvents.Publish(new(id, "logs-c", "parse", "json_invalid", "JSON 格式错误", DateTimeOffset.UtcNow));
        using (var worker = Worker()) await worker.RunOnceAsync(default);
        Assert.Equal(3, sender.Messages.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqliteFailureIsolatesTheChannelAndProtectsDurableReservations(bool afterSend)
    {
        const long id = 8_700_000_000_000_000_001;
        var directory = Directory.CreateTempSubdirectory("sdata-notification-retry-");
        var settings = new Settings(id);
        settings.Instance.NotificationChannelIds = ["1", "2", "3"];
        var sender = new Sender();
        try
        {
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db")))
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                await db.Database.EnsureCreatedAsync();
                db.NotificationChannels.AddRange(Enumerable.Range(1, 3).Select(value => new NotificationChannelEntity
                {
                    Id = value, Enabled = true, Name = $"fixture-{value}", Type = "webhook", ProtectedConfig = "unused",
                }));
                await db.SaveChangesAsync();
                if (afterSend)
                {
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER fault AFTER UPDATE OF delivery_status ON mq_notification_state
                        WHEN NEW.topic = 'faulty' AND NEW.channel_id = 2 AND NEW.delivery_status = 'failed'
                        BEGIN SELECT RAISE(ABORT, 'fixture completion failure'); END
                        """);
                }
                else
                {
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER fault BEFORE INSERT ON mq_notification_state
                        WHEN NEW.topic = 'faulty' AND NEW.channel_id = 2
                        BEGIN SELECT RAISE(ABORT, 'fixture reservation failure'); END
                        """);
                }
            }

            using var worker = new MqNotificationWorker(services.GetRequiredService<IServiceScopeFactory>(),
                settings, new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);
            MqFailureEvents.Publish(new(id, "faulty", "parse", "bad", "fixture", DateTimeOffset.UtcNow));
            MqFailureEvents.Publish(new(id, "healthy", "parse", "bad", "fixture", DateTimeOffset.UtcNow));
            await worker.RunOnceAsync(default);

            Assert.Equal(new long[] { 1, 2, 3 }, ChannelsFor("healthy"));
            Assert.Equal(afterSend ? new long[] { 1, 2, 3 } : [1, 3], ChannelsFor("faulty"));
            if (afterSend)
            {
                Assert.Contains(MqNotificationRuntime.Snapshot(), item => item.InstanceId == id &&
                    item.Topic == "faulty" && item.ChannelId == "2" && item.Status == "unknown");
            }

            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fault");
            }

            await worker.RunOnceAsync(default);
            await worker.RunOnceAsync(default);
            Assert.Equal(new long[] { 1, 2, 3 }, ChannelsFor("faulty"));
            Assert.Equal(new long[] { 1, 2, 3 }, ChannelsFor("healthy"));
            await using var readScope = services.CreateAsyncScope();
            var store = readScope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var state = await store.MqNotificationStates.SingleAsync(item => item.Topic == "faulty" && item.ChannelId == 2);
            Assert.Equal(afterSend ? "sending" : "failed", state.DeliveryStatus);
            Assert.Equal(0, state.SuppressedCount);
            if (afterSend)
            {
                MqFailureEvents.Publish(new(id, "faulty", "parse", "bad", "fixture", DateTimeOffset.UtcNow));
                await worker.RunOnceAsync(default);
                Assert.Equal(new long[] { 1, 2, 3 }, ChannelsFor("faulty"));
                Assert.Contains(MqNotificationRuntime.Snapshot(), item => item.InstanceId == id &&
                    item.Topic == "faulty" && item.ChannelId == "2" && item.Status == "unknown" && item.SuppressedCount == 1);
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }

        long[] ChannelsFor(string topic) => sender.Deliveries
            .Where(item => item.Message.Body.Contains($"主题：{topic}\n"))
            .Select(item => item.ChannelId).Order().ToArray();
    }

    [Theory]
    [InlineData("enabled", true)]
    [InlineData("disabled", true)]
    [InlineData("missing", true)]
    [InlineData("enabled", false)]
    [InlineData("missing", false)]
    public async Task ChannelAndCooldownUseOneReadBeforeAnyCapacityCheck(string channelStatus, bool hasCooldown)
    {
        const long id = 8_700_000_000_000_000_100;
        var directory = Directory.CreateTempSubdirectory("sdata-notification-query-");
        try
        {
            var sender = new Sender();
            var reads = new ReadCounter();
            var settings = new Settings(id);
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db"))
                    .AddInterceptors(reads))
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                await db.Database.EnsureCreatedAsync();
                if (channelStatus != "missing")
                {
                    db.NotificationChannels.Add(new NotificationChannelEntity
                    {
                        Id = 1, Enabled = channelStatus == "enabled", Name = "fixture", Type = "webhook", ProtectedConfig = "unused",
                    });
                }

                if (hasCooldown)
                {
                    db.MqNotificationStates.Add(new MqNotificationStateEntity
                    {
                        Id = 2, InstanceId = id, Topic = "fixture", ChannelId = 1, SuppressedCount = 4,
                        SuppressedUntil = DateTimeOffset.UtcNow.AddHours(1), DeliveryStatus = "sent",
                    });
                }

                await db.SaveChangesAsync();
            }

            using var worker = new MqNotificationWorker(services.GetRequiredService<IServiceScopeFactory>(),
                settings, new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);
            reads.Count = 0;
            MqFailureEvents.Publish(new(id, "fixture", "parse", "bad", "fixture", DateTimeOffset.UtcNow, 3));
            await worker.RunOnceAsync(default);
            Assert.Equal(hasCooldown ? 1 : 2, reads.Count);
            Assert.Equal(channelStatus == "enabled" && !hasCooldown ? 1 : 0, sender.Messages.Count);

            await using var readScope = services.CreateAsyncScope();
            var store = readScope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var state = await store.MqNotificationStates.SingleAsync(item => item.Topic == "fixture" && item.ChannelId == 1);
            Assert.Equal(channelStatus == "enabled" ? (hasCooldown ? "sent" : "failed") : "disabled", state.DeliveryStatus);
            Assert.Equal(hasCooldown ? (channelStatus == "enabled" ? 7 : 4) : (channelStatus == "enabled" ? 2 : 0),
                state.SuppressedCount);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SuppressionBatchCommitsOnceOrFallsBackWithoutDoublingCounts(bool failBatch, bool channelAlias)
    {
        const long id = 8_700_000_000_000_000_200;
        var directory = Directory.CreateTempSubdirectory("sdata-notification-batch-");
        try
        {
            var counter = new SaveCounter();
            var sender = new Sender();
            var settings = new Settings(id);
            settings.Instance.NotificationChannelIds = channelAlias ? ["1", "01", "2", "3"] : ["1", "2", "3"];
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db"))
                    .AddInterceptors(counter))
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                await db.Database.EnsureCreatedAsync();
                foreach (var channel in Enumerable.Range(1, 3))
                {
                    db.NotificationChannels.Add(new NotificationChannelEntity
                    {
                        Id = channel, Enabled = true, Name = $"fixture-{channel}", Type = "webhook", ProtectedConfig = "unused",
                    });
                    db.MqNotificationStates.Add(new MqNotificationStateEntity
                    {
                        Id = 10 + channel, InstanceId = id, Topic = "batch", ChannelId = channel, SuppressedCount = 4,
                        SuppressedUntil = DateTimeOffset.UtcNow.AddHours(1), DeliveryStatus = "sent",
                    });
                }

                await db.SaveChangesAsync();
                if (failBatch)
                {
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER fail_suppression BEFORE UPDATE OF suppressed_count ON mq_notification_state
                        WHEN NEW.channel_id = 2
                        BEGIN SELECT RAISE(ABORT, 'fixture suppression failure'); END
                        """);
                }
            }

            using var worker = new MqNotificationWorker(services.GetRequiredService<IServiceScopeFactory>(),
                settings, new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);
            counter.Count = 0;
            MqFailureEvents.Publish(new(id, "batch", "parse", "fixture", "fixture", DateTimeOffset.UtcNow, 3));
            await worker.RunOnceAsync(default);
            var calls = counter.Count;
            var firstCount = channelAlias ? 10L : 7L;
            Assert.Equal(new long[] { firstCount, failBatch ? 4 : 7, 7 }, await Counts());
            Assert.Empty(sender.Messages);
            if (failBatch)
            {
                await using (var scope = services.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                    await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_suppression");
                }

                await worker.RunOnceAsync(default);
                Assert.Equal(new long[] { 7, 7, 7 }, await Counts());
                Assert.Empty(sender.Messages);
            }

            Assert.Equal(failBatch ? 4 : channelAlias ? 2 : 1, calls);

            async Task<long[]> Counts()
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                return await db.MqNotificationStates.Where(state => state.InstanceId == id)
                    .OrderBy(state => state.ChannelId).Select(state => state.SuppressedCount).ToArrayAsync();
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapacityCountsDurableReservationsEvenWhenOneChannelFails(bool afterSend)
    {
        const long id = 8_700_000_000_000_000_300;
        var directory = Directory.CreateTempSubdirectory("sdata-notification-capacity-");
        try
        {
            var reads = new ReadCounter();
            var sender = new Sender();
            var settings = new Settings(id);
            settings.Instance.NotificationChannelIds = ["1", "2", "3", "4"];
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db"))
                    .AddInterceptors(reads))
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                await db.Database.EnsureCreatedAsync();
                db.NotificationChannels.AddRange(Enumerable.Range(1, 4).Select(channel => new NotificationChannelEntity
                {
                    Id = channel, Enabled = true, Name = $"fixture-{channel}", Type = "webhook", ProtectedConfig = "unused",
                }));
                db.MqNotificationStates.AddRange(Enumerable.Range(0, afterSend ? 4095 : 4094)
                    .Select(index => new MqNotificationStateEntity
                    {
                        Id = 1_000 + index, InstanceId = id, Topic = $"seed-{index}", ChannelId = 1,
                    }));
                await db.SaveChangesAsync();
                if (afterSend)
                {
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER fail_capacity AFTER UPDATE OF delivery_status ON mq_notification_state
                        WHEN NEW.topic = 'reserve' AND NEW.channel_id = 1 AND NEW.delivery_status = 'failed'
                        BEGIN SELECT RAISE(ABORT, 'fixture completion failure'); END
                        """);
                }
                else
                {
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER fail_capacity BEFORE INSERT ON mq_notification_state
                        WHEN NEW.topic = 'reserve' AND NEW.channel_id = 1
                        BEGIN SELECT RAISE(ABORT, 'fixture reservation failure'); END
                        """);
                }
            }

            using var worker = new MqNotificationWorker(services.GetRequiredService<IServiceScopeFactory>(),
                settings, new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);
            MqFailureEvents.Publish(new(id, "reserve", "parse", "fixture", "fixture", DateTimeOffset.UtcNow));
            await worker.RunOnceAsync(default);
            var countQueries = reads.CapacityChecks;
            Assert.Equal(afterSend ? new long[] { 1 } : [2, 3], sender.Deliveries.Select(item => item.ChannelId).ToArray());
            Assert.Contains(MqNotificationRuntime.Snapshot(), item => item.InstanceId == id &&
                item.Topic == "reserve" && item.ChannelId == "4" && item.Status == "capacity");
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                Assert.Equal(4096, await db.MqNotificationStates.CountAsync());
                if (afterSend)
                {
                    var reserved = await db.MqNotificationStates.SingleAsync(item => item.Topic == "reserve");
                    Assert.Equal("sending", reserved.DeliveryStatus);
                }
                else
                {
                    await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_capacity");
                    await db.MqNotificationStates.Where(item => item.Topic == "seed-0").ExecuteDeleteAsync();
                }
            }

            if (!afterSend)
            {
                reads.CapacityChecks = 0;
                await worker.RunOnceAsync(default);
                Assert.Equal(1, reads.CapacityChecks);
                Assert.Equal(new long[] { 2, 3, 1 }, sender.Deliveries.Select(item => item.ChannelId).ToArray());
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                Assert.Equal(4096, await db.MqNotificationStates.CountAsync());
            }

            Assert.Equal(afterSend ? 1 : 2, countQueries);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryOutcomesBatchAfterReservationsAndNeverResendOnWriteFailure(bool failFinalSave)
    {
        const long id = 8_700_000_000_000_000_400;
        var directory = Directory.CreateTempSubdirectory("sdata-notification-outcomes-");
        try
        {
            var settings = new Settings(id);
            settings.Instance.NotificationChannelIds = ["1", "2", "3"];
            var count = new SaveCounter();
            var sender = new Sender();
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db"))
                    .AddInterceptors(count))
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                await db.Database.EnsureCreatedAsync();
                db.NotificationChannels.AddRange(Enumerable.Range(1, 3).Select(channel => new NotificationChannelEntity
                {
                    Id = channel, Enabled = true, Name = $"fixture-{channel}", Type = "webhook", ProtectedConfig = "unused",
                }));
                await db.SaveChangesAsync();
                if (failFinalSave)
                {
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER fail_outcome BEFORE UPDATE OF delivery_status ON mq_notification_state
                        WHEN NEW.channel_id = 2 AND NEW.delivery_status = 'failed'
                        BEGIN SELECT RAISE(ABORT, 'fixture outcome failure'); END
                        """);
                }
            }

            sender.BeforeSendAsync = async channel =>
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                var row = await db.MqNotificationStates.SingleAsync(state => state.ChannelId == channel);
                Assert.Equal("sending", row.DeliveryStatus);
                Assert.True(row.SuppressedUntil > DateTimeOffset.UtcNow);
            };
            count.Count = 0;
            using var worker = new MqNotificationWorker(services.GetRequiredService<IServiceScopeFactory>(),
                settings, new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);
            MqFailureEvents.Publish(new(id, "outcomes", "parse", "fixture", "fixture", DateTimeOffset.UtcNow, 3));
            await worker.RunOnceAsync(default);
            Assert.Equal(new long[] { 1, 2, 3 }, sender.Deliveries.Select(item => item.ChannelId).ToArray());
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                var rows = await db.MqNotificationStates.OrderBy(state => state.ChannelId).ToArrayAsync();
                Assert.Equal(new[] { "failed", failFinalSave ? "sending" : "failed", "failed" },
                    rows.Select(state => state.DeliveryStatus).ToArray());
                Assert.Equal(new long[] { 2, failFinalSave ? 0 : 2, 2 }, rows.Select(state => state.SuppressedCount).ToArray());
            }

            var writes = count.Count;
            Assert.Contains(MqNotificationRuntime.Snapshot(), item => item.InstanceId == id && item.ChannelId == "2"
                && item.Status == (failFinalSave ? "unknown" : "failed"));
            await worker.RunOnceAsync(default);
            Assert.Equal(3, sender.Deliveries.Count);
            Assert.Equal(failFinalSave ? 7 : 4, writes);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("reservation")]
    [InlineData("sender")]
    public async Task ReusesDeliveryContextAndReopensItAfterChannelFailure(string failure)
    {
        var failReservation = failure == "reservation";
        var failSender = failure == "sender";
        const long id = 8_700_000_000_000_000_500;
        var directory = Directory.CreateTempSubdirectory("sdata-notification-scope-");
        try
        {
            var settings = new Settings(id);
            settings.Instance.NotificationChannelIds = ["1", "2", "3", "4"];
            var reads = new ReadCounter();
            var sender = new Sender();
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db"))
                    .AddInterceptors(reads))
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                await db.Database.EnsureCreatedAsync();
                db.NotificationChannels.AddRange(Enumerable.Range(1, 4).Select(channel => new NotificationChannelEntity
                {
                    Id = channel, Enabled = true, Name = $"fixture-{channel}", Type = "webhook", ProtectedConfig = "unused",
                }));
                await db.SaveChangesAsync();
                if (failReservation)
                {
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER fail_reservation BEFORE INSERT ON mq_notification_state
                        WHEN NEW.channel_id = 2
                        BEGIN SELECT RAISE(ABORT, 'fixture reservation failure'); END
                        """);
                }
            }

            sender.BeforeSendAsync = async channel =>
            {
                if (channel == 2 && failSender) throw new InvalidOperationException("fixture sender failure");
                if (channel != 1) return;
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
                await db.NotificationChannels.Where(item => item.Id == 3)
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.Enabled, false));
            };
            reads.StateReadContexts.Clear();
            using var worker = new MqNotificationWorker(services.GetRequiredService<IServiceScopeFactory>(),
                settings, new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);
            MqFailureEvents.Publish(new(id, "context", "parse", "fixture", "fixture", DateTimeOffset.UtcNow));
            await worker.RunOnceAsync(default);
            var contexts = reads.StateReadContexts.ToArray();
            Assert.Equal(4, contexts.Length);
            Assert.Equal(failure == "none" ? 1 : 2, contexts.Distinct().Count());
            if (failure != "none")
            {
                Assert.Equal(contexts[0], contexts[1]);
                Assert.Equal(contexts[2], contexts[3]);
                Assert.NotEqual(contexts[1], contexts[2]);
            }

            Assert.Equal(failure == "none" ? new long[] { 1, 2, 4 } : [1, 4], sender.Deliveries.Select(item => item.ChannelId).ToArray());
            await using var readScope = services.CreateAsyncScope();
            var store = readScope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var states = await store.MqNotificationStates.Where(item => item.Topic == "context").OrderBy(item => item.ChannelId).ToArrayAsync();
            Assert.Equal(failReservation ? new long[] { 1, 3, 4 } : [1, 2, 3, 4], states.Select(item => item.ChannelId).ToArray());
            Assert.All(states, state => Assert.Equal(state.ChannelId == 3 ? "disabled" : "failed", state.DeliveryStatus));
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task DeliveryLookupSupportsBothSqliteModelsAndRetriesAfterCancellation()
    {
        var directory = Directory.CreateTempSubdirectory("sdata-notification-query-");
        try
        {
            const long id = 8_700_000_000_000_000_510;
            var reads = new ReadCounter();
            var sender = new Sender();
            await using var baseServices = new ServiceCollection()
                .AddDbContext<DatabaseContext>(Configure)
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using var sqliteServices = new ServiceCollection()
                .AddDbContext<DatabaseContext, SqliteDatabaseContext>(Configure)
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using var baseScope = baseServices.CreateAsyncScope();
            await using var sqliteScope = sqliteServices.CreateAsyncScope();
            var baseDb = baseScope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var sqliteDb = sqliteScope.ServiceProvider.GetRequiredService<DatabaseContext>();
            Assert.NotSame(baseDb.Model, sqliteDb.Model);
            await sqliteDb.Database.EnsureCreatedAsync();
            sqliteDb.NotificationChannels.Add(new NotificationChannelEntity
            {
                Id = 1, Enabled = true, Name = "fixture", Type = "webhook", ProtectedConfig = "unused",
            });
            await sqliteDb.SaveChangesAsync();

            using var baseWorker = new MqNotificationWorker(baseServices.GetRequiredService<IServiceScopeFactory>(),
                new Settings(id), new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);
            MqFailureEvents.Publish(new(id, "base-model", "parse", "fixture", "fixture", DateTimeOffset.UtcNow));
            await baseWorker.RunOnceAsync(default);
            Assert.Single(sender.Deliveries);

            using var sqliteWorker = new MqNotificationWorker(sqliteServices.GetRequiredService<IServiceScopeFactory>(),
                new Settings(id + 1), new DefaultIdProvider(2), NullLogger<MqNotificationWorker>.Instance);
            using var stop = new CancellationTokenSource();
            reads.BeforeStateRead = token =>
            {
                Assert.Equal(stop.Token, token);
                stop.Cancel();
            };
            MqFailureEvents.Publish(new(id + 1, "sqlite-model", "parse", "fixture", "fixture", DateTimeOffset.UtcNow));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sqliteWorker.RunOnceAsync(stop.Token));
            Assert.Single(sender.Deliveries);

            reads.BeforeStateRead = null;
            await sqliteWorker.RunOnceAsync(default);
            Assert.Equal(2, sender.Deliveries.Count);
            var states = await sqliteDb.MqNotificationStates.OrderBy(state => state.InstanceId).ToArrayAsync();
            Assert.Equal(new[] { "base-model", "sqlite-model" }, states.Select(state => state.Topic));
            Assert.All(states, state => Assert.Equal("failed", state.DeliveryStatus));

            void Configure(DbContextOptionsBuilder builder)
                => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db")).AddInterceptors(reads);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task IdleTickSkipsSettingsAndPendingDeliveryReadsUpdatedConfiguration()
    {
        const long id = 8_700_000_000_000_000_530;
        var directory = Directory.CreateTempSubdirectory("sdata-notification-idle-");
        MqFailureEvents.Drain(2048);
        try
        {
            var sender = new Sender();
            var reads = 0;
            var settings = new Settings(id) { BeforeReadMqInstances = () => reads++ };
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db")))
                .AddSingleton<INotificationSender>(sender).BuildServiceProvider();
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.EnsureCreatedAsync();
            db.NotificationChannels.Add(new NotificationChannelEntity
            {
                Id = 1, Enabled = true, Name = "fixture", Type = "webhook", ProtectedConfig = "unused",
            });
            await db.SaveChangesAsync();
            using var worker = new MqNotificationWorker(services.GetRequiredService<IServiceScopeFactory>(),
                settings, new DefaultIdProvider(1), NullLogger<MqNotificationWorker>.Instance);

            await worker.RunOnceAsync(default);
            Assert.Equal(0, reads);

            MqFailureEvents.Publish(new(id, "idle", "parse", "fixture", "fixture", DateTimeOffset.UtcNow));
            settings.BeforeReadMqInstances = () => throw new InvalidOperationException("fixture settings unavailable");
            await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunOnceAsync(default));
            Assert.Empty(sender.Deliveries);

            using var stop = new CancellationTokenSource();
            settings.BeforeReadMqInstances = stop.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.RunOnceAsync(stop.Token));
            Assert.Empty(sender.Deliveries);

            settings.Instance.Name = "updated name";
            settings.BeforeReadMqInstances = () => reads++;
            await worker.RunOnceAsync(default);
            Assert.Equal("SData 消费失败：updated name", Assert.Single(sender.Messages).Title);
            Assert.Equal("failed", (await db.MqNotificationStates.SingleAsync()).DeliveryStatus);
            await worker.RunOnceAsync(default);
            Assert.Equal(1, reads);
        }
        finally
        {
            MqFailureEvents.Drain(2048);
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    private sealed class ReadCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public int CapacityChecks { get; set; }

        public List<Guid> StateReadContexts { get; } = [];

        public Action<CancellationToken>? BeforeStateRead { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                Count++;
                if (command.CommandText.TrimStart().StartsWith("SELECT COUNT(", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("mq_notification_state", StringComparison.Ordinal))
                {
                    CapacityChecks++;
                }
                else if (command.CommandText.Contains("mq_notification_state", StringComparison.Ordinal) && eventData.Context != null)
                {
                    StateReadContexts.Add(eventData.Context.ContextId.InstanceId);
                    BeforeStateRead?.Invoke(cancellationToken);
                }
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task ReconcileDetectsInPlaceFileRuleChangesWithReusableFingerprints()
    {
        const long firstId = 8_700_000_000_000_000_560;
        const long secondId = firstId + 1;
        const long rejectedId = secondId + 1;
        var parser = new MqParserOptions { Pattern = "(?<msg>甲)", SeverityMap = new() { ["级别"] = "INFO" } };
        var options = new SystemOptions
        {
            Mq = [
                new()
                {
                    Id = firstId, Enabled = true, BootstrapServers = "unused",
                    Topics = [new() { Name = "规则\"甲", Format = MqLogFormat.Regex, Parser = parser }],
                },
                new()
                {
                    Id = secondId, Enabled = true, BootstrapServers = "unused",
                    Topics = [new() { Name = "other" }],
                },
            ],
        };
        var originalFingerprints = MqConsumerManagerService.ComputeDesired(options.Mq);
        foreach (var instance in options.Mq)
        {
            Assert.Equal(originalFingerprints[instance.Id].Fingerprint,
                JsonSerializer.Serialize(instance, MqInstanceFingerprintJsonContext.Default.MqInstanceOptions));
        }

        using var manager = new MqConsumerManagerService(SystemSettingsProvider.FileOnly(options),
            new SData.Store.IngestBuffer(new SData.Store.TuningState()), new MqLogDecoder(new SData.Ingest.Services.OtlpProtoParserService()),
            NullLogger<MqConsumerManagerService>.Instance);
        var entries = (Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>)typeof(MqConsumerManagerService)
            .GetField("_consumerEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
        entries["kafka"] = (_, token) => Task.Delay(Timeout.Infinite, token);
        try
        {
            await manager.ReconcileAsync();
            var first = Session(firstId);
            var second = Session(secondId);
            await manager.ReconcileAsync();
            Assert.Equal(first, Session(firstId));
            Assert.Equal(second, Session(secondId));

            parser.Pattern = "(?<msg>乙)";
            await manager.ReconcileAsync();
            Assert.NotEqual(first, Session(firstId));
            Assert.Equal(second, Session(secondId));

            first = Session(firstId);
            options.Mq[1].Topics[0].Service = "new service";
            await manager.ReconcileAsync();
            Assert.Equal(first, Session(firstId));
            Assert.NotEqual(second, Session(secondId));

            second = Session(secondId);
            var originalTopics = options.Mq[0].Topics;
            var suffix = new string('x', 160);
            options.Mq[0].Topics = Enumerable.Range(0, 384)
                .Select(index => new MqTopicOptions { Name = $"expanded-{index}-{suffix}" }).ToList();
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(options.Mq[0], MqInstanceFingerprintJsonContext.Default.MqInstanceOptions).Length > 64 * 1024);

            var secondTopics = options.Mq[1].Topics;
            options.Mq[1].Topics = null!;
            options.Mq.Insert(1, new()
            {
                Id = rejectedId, Enabled = true, BootstrapServers = "unused", Topics = [new() { Name = "aborted" }],
            });
            await manager.ReconcileAsync();
            Assert.Equal(first, Session(firstId));
            Assert.Equal(second, Session(secondId));
            Assert.DoesNotContain(MqRuntime.Snapshot(), item => item.InstanceId == rejectedId);

            options.Mq.RemoveAt(1);
            options.Mq[1].Topics = secondTopics;
            await manager.ReconcileAsync();
            Assert.NotEqual(first, Session(firstId));
            Assert.Equal(second, Session(secondId));
            Assert.DoesNotContain(MqRuntime.Snapshot(), item => item.InstanceId == rejectedId);

            first = Session(firstId);
            options.Mq[0].Topics = originalTopics;
            await manager.ReconcileAsync();
            Assert.NotEqual(first, Session(firstId));
            Assert.Equal(second, Session(secondId));

            first = Session(firstId);
            await manager.ReconcileAsync();
            Assert.Equal(first, Session(firstId));
            Assert.Equal(second, Session(secondId));
        }
        finally
        {
            options.Mq.Clear();
            await manager.ReconcileAsync();
        }

        static string Session(long id) => MqRuntime.Snapshot().Single(item => item.InstanceId == id).SessionId;
    }

    [Fact]
    public async Task ReconcileReusesSavedConfigurationAndRestartsOnlyTheChangedInstance()
    {
        const long firstId = 8_700_000_000_000_000_550;
        const long secondId = firstId + 1;
        const long fallbackId = firstId + 2;
        var directory = Directory.CreateTempSubdirectory("sdata-mq-reconcile-config-");
        try
        {
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext, SqliteDatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db")))
                .BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            await using (var scope = scopes.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.EnsureCreatedAsync();
            }

            var options = new SystemOptions { Mq = [new() { Id = fallbackId }] };
            ISystemSettingsProvider settings = new SystemSettingsProvider(options, scopes, new DefaultIdProvider(1),
                NullLogger<SystemSettingsProvider>.Instance);
            var instances = new[] { CreateInstance(firstId), CreateInstance(secondId) };
            var json = JsonSerializer.Serialize(instances, SystemSettingsProvider.JsonOptions);
            await settings.SaveAsync(SettingKeys.Mq, json, default);

            var saved = settings.ReadMqInstances(null);
            Assert.NotNull(saved.Revision);
            Assert.Equal(2, saved.Instances!.Count);
            var unchanged = settings.ReadMqInstances(saved.Revision);
            Assert.Null(unchanged.Instances);
            Assert.Same(saved.Revision, unchanged.Revision);
            settings.GetMqInstances()[0].Topics.Clear();
            Assert.Single(settings.GetMqInstances()[0].Topics);

            using var manager = new MqConsumerManagerService(settings,
                new SData.Store.IngestBuffer(new SData.Store.TuningState()), new MqLogDecoder(new SData.Ingest.Services.OtlpProtoParserService()),
                NullLogger<MqConsumerManagerService>.Instance);
            var entries = (Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>)typeof(MqConsumerManagerService)
                .GetField("_consumerEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
            entries["kafka"] = (_, token) => Task.Delay(Timeout.Infinite, token);
            try
            {
                await manager.ReconcileAsync();
                var firstSession = Session(firstId);
                var secondSession = Session(secondId);
                await manager.ReconcileAsync();
                await settings.SaveAsync(SettingKeys.Mq, new string(json.ToCharArray()), default);
                await manager.ReconcileAsync();
                Assert.Equal(firstSession, Session(firstId));
                Assert.Equal(secondSession, Session(secondId));

                instances[0].Topics[0].Parser!.SeverityMap!["notice"] = "WARN";
                await settings.SaveAsync(SettingKeys.Mq, JsonSerializer.Serialize(instances, SystemSettingsProvider.JsonOptions), default);
                await manager.ReconcileAsync();
                Assert.NotEqual(firstSession, Session(firstId));
                Assert.Equal(secondSession, Session(secondId));

                var changedSession = Session(firstId);
                Assert.True(manager.RequestRetry(firstId));
                await manager.ReconcileAsync();
                Assert.NotEqual(changedSession, Session(firstId));
                Assert.Equal(secondSession, Session(secondId));

                await settings.SaveAsync(SettingKeys.Mq, "{", default);
                await manager.ReconcileAsync();
                Assert.DoesNotContain(MqRuntime.Snapshot(), item => item.InstanceId is firstId or secondId);
                Assert.Equal("disabled", MqRuntime.Snapshot().Single(item => item.InstanceId == fallbackId).State);
                options.Mq[0].Id++;
                await manager.ReconcileAsync();
                Assert.DoesNotContain(MqRuntime.Snapshot(), item => item.InstanceId == fallbackId);
                Assert.Equal("disabled", MqRuntime.Snapshot().Single(item => item.InstanceId == fallbackId + 1).State);

                options.Mq[0] = CreateInstance(fallbackId + 1);
                await manager.ReconcileAsync();
                Assert.True(manager.RequestRetry(fallbackId + 1));
                Assert.False(manager.RequestRetry(firstId));

                await settings.SaveAsync(SettingKeys.Mq, json, default);
                await manager.ReconcileAsync();
                var restoredFirst = Session(firstId);
                var restoredSecond = Session(secondId);
                Assert.NotEqual(firstSession, restoredFirst);
                Assert.NotEqual(secondSession, restoredSecond);
                Assert.DoesNotContain(MqRuntime.Snapshot(), item => item.InstanceId == fallbackId + 1);

                await manager.ReconcileAsync();
                Assert.Equal(restoredFirst, Session(firstId));
                Assert.Equal(restoredSecond, Session(secondId));
                Assert.True(manager.RequestRetry(firstId));
                Assert.False(manager.RequestRetry(fallbackId + 1));
            }
            finally
            {
                options.Mq.Clear();
                await settings.SaveAsync(SettingKeys.Mq, "[]", default);
                await manager.ReconcileAsync();
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }

        static string Session(long id) => MqRuntime.Snapshot().Single(item => item.InstanceId == id).SessionId;

        static MqInstanceOptions CreateInstance(long id) => new()
        {
            Id = id, Enabled = true, BootstrapServers = "unused",
            Topics = [new()
            {
                Name = "logs", Format = MqLogFormat.Regex,
                Parser = new() { Pattern = "(?<msg>.*)", SeverityMap = new() { ["notice"] = "INFO" } },
            }],
        };
    }

    [Fact]
    public async Task ReconcilePrunesStaleRuntimeWhileAnActiveTopicIsLocked()
    {
        const long activeId = 8_700_000_000_000_000_540;
        const long staleId = activeId + 1;
        const long disabledId = activeId + 2;
        var options = new SystemOptions
        {
            Mq = [
                new MqInstanceOptions
                {
                    Id = activeId, Enabled = true, BootstrapServers = "unused", Topics = [new() { Name = "logs" }],
                },
                new MqInstanceOptions { Id = disabledId },
            ],
        };
        using var manager = new MqConsumerManagerService(SystemSettingsProvider.FileOnly(options),
            new SData.Store.IngestBuffer(new SData.Store.TuningState()), new MqLogDecoder(new SData.Ingest.Services.OtlpProtoParserService()),
            NullLogger<MqConsumerManagerService>.Instance);
        var entries = (Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>)typeof(MqConsumerManagerService)
            .GetField("_consumerEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
        var consumerExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        entries["kafka"] = (_, _) => consumerExit.Task;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseTopic = new ManualResetEventSlim();
        Task? update = null;
        Task? reconcile = null;
        try
        {
            await manager.ReconcileAsync();
            var session = MqRuntime.Snapshot().Single(item => item.InstanceId == activeId).SessionId;
            MqRuntime.Start(staleId, [("stale", "exact")]);
            update = Task.Run(() => MqRuntime.Matched(activeId, "logs", "exact", HoldTopic()));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            reconcile = Task.Run(manager.ReconcileAsync);
            await reconcile.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(update.IsCompleted);
            releaseTopic.Set();
            await update;

            var snapshot = MqRuntime.Snapshot();
            Assert.DoesNotContain(snapshot, item => item.InstanceId == staleId);
            var active = Assert.Single(snapshot, item => item.InstanceId == activeId);
            Assert.Equal(session, active.SessionId);
            Assert.Equal(1, Assert.Single(active.Topics).MatchedTopics);
            Assert.Equal("disabled", Assert.Single(snapshot, item => item.InstanceId == disabledId).State);

            options.Mq.RemoveAt(0);
            await manager.ReconcileAsync();
            Assert.Equal(session, Assert.Single(MqRuntime.Snapshot(), item => item.InstanceId == activeId).SessionId);
            consumerExit.SetResult();
            await manager.ReconcileAsync();
            Assert.DoesNotContain(MqRuntime.Snapshot(), item => item.InstanceId == activeId);

            options.Mq.Clear();
            await manager.ReconcileAsync();
            Assert.DoesNotContain(MqRuntime.Snapshot(), item => item.InstanceId is activeId or disabledId);
        }
        finally
        {
            releaseTopic.Set();
            consumerExit.TrySetResult();
            if (update != null) await update;
            if (reconcile != null) await reconcile;
            options.Mq.Clear();
            await manager.ReconcileAsync();
        }

        IEnumerable<string> HoldTopic()
        {
            entered.SetResult();
            releaseTopic.Wait();
            yield return "logs";
        }
    }

    [Fact]
    public async Task ReconcileRestartsReadyConsumersWhileOthersAreStillStopping()
    {
        const long firstId = 8_700_000_000_000_000_570;
        var options = new SystemOptions { Mq = Enumerable.Range(0, 3).Select(CreateInstance).ToList() };
        using var manager = new MqConsumerManagerService(SystemSettingsProvider.FileOnly(options),
            new SData.Store.IngestBuffer(new SData.Store.TuningState()), new MqLogDecoder(new SData.Ingest.Services.OtlpProtoParserService()),
            NullLogger<MqConsumerManagerService>.Instance);
        var entries = (Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>)typeof(MqConsumerManagerService)
            .GetField("_consumerEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
        var started = Signals();
        var restarted = Signals();
        var cancelled = Signals();
        var launches = new int[4];
        var releaseConsumers = Signals();
        using var releaseCallback = new ManualResetEventSlim();
        entries["kafka"] = async (instance, token) =>
        {
            var index = (int)(instance.Id - firstId);
            var generation = Interlocked.Increment(ref launches[index]);
            if (generation == 1 && index < 2)
            {
                using var registration = token.Register(() =>
                {
                    cancelled[index].TrySetResult();
                    if (index == 0) releaseCallback.Wait();
                });
                started[index].TrySetResult();
                await releaseConsumers[index].Task;
                return;
            }

            (generation == 1 ? started : restarted)[index].TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        Task? reconcile = null;
        try
        {
            await manager.ReconcileAsync();
            await Task.WhenAll(started.Take(3).Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(manager.RequestRetry(firstId));
            Assert.True(manager.RequestRetry(firstId));
            options.Mq[1].GroupId = "changed";
            options.Mq[2].GroupId = "changed";
            options.Mq.Add(CreateInstance(3));

            reconcile = Task.Run(manager.ReconcileAsync);
            await Task.WhenAll(cancelled[0].Task, cancelled[1].Task, restarted[2].Task, started[3].Task)
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(restarted[0].Task.IsCompleted);
            Assert.False(restarted[1].Task.IsCompleted);
            releaseConsumers[1].SetResult();
            await restarted[1].Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(restarted[0].Task.IsCompleted);

            await reconcile.WaitAsync(TimeSpan.FromSeconds(7));
            Assert.False(restarted[0].Task.IsCompleted);
            Assert.Equal(2, launches[1]);

            releaseCallback.Set();
            releaseConsumers[0].TrySetResult();
            await manager.ReconcileAsync();
            await Task.WhenAll(restarted[0].Task, restarted[1].Task).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { 2, 2, 2, 1 }, launches);
        }
        finally
        {
            releaseCallback.Set();
            releaseConsumers[0].TrySetResult();
            releaseConsumers[1].TrySetResult();
            if (reconcile != null) await reconcile;
            options.Mq.Clear();
            await manager.ReconcileAsync();
        }

        static TaskCompletionSource[] Signals() => Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        static MqInstanceOptions CreateInstance(int index) => new()
        {
            Id = firstId + index, Enabled = true, BootstrapServers = "unused",
            Topics = [new() { Name = "logs" }],
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedOutConsumerExitWakesTheManagerAndUsesLatestConfiguration(bool reconcileWhileWaiting)
    {
        const long id = 8_700_000_000_000_000_580;
        var options = new SystemOptions { Mq = [CreateInstance("initial")] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replaced = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new MqConsumerManagerService(SystemSettingsProvider.FileOnly(options),
            new SData.Store.IngestBuffer(new SData.Store.TuningState()), new MqLogDecoder(new SData.Ingest.Services.OtlpProtoParserService()),
            new StopTimeoutLogger(timedOut));
        var entries = (Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>)typeof(MqConsumerManagerService)
            .GetField("_consumerEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
        var launches = 0;
        entries["kafka"] = async (instance, token) =>
        {
            if (Interlocked.Increment(ref launches) == 1)
            {
                started.SetResult();
                await release.Task;
                return;
            }

            replaced.TrySetResult(instance.GroupId);
            await Task.Delay(Timeout.Infinite, token);
        };

        Task? probe = null;
        try
        {
            await manager.StartAsync(default);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(manager.RequestRetry(id));
            await timedOut.Task.WaitAsync(TimeSpan.FromSeconds(8));
            if (reconcileWhileWaiting)
            {
                probe = manager.ReconcileAsync();
                await probe.WaitAsync(TimeSpan.FromSeconds(3));
            }

            Assert.Equal(1, Volatile.Read(ref launches));
            options.Mq = [CreateInstance("latest")];
            release.SetResult();
            Assert.Equal("latest", await replaced.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(2, Volatile.Read(ref launches));
        }
        finally
        {
            release.TrySetResult();
            if (probe != null) await probe;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await manager.StopAsync(stop.Token);
            MqRuntime.Remove(id);
        }

        static MqInstanceOptions CreateInstance(string group) => new()
        {
            Id = id, Enabled = true, BootstrapServers = "unused", GroupId = group, Topics = [new() { Name = "logs" }],
        };
    }

    private sealed class StopTimeoutLogger(TaskCompletionSource timedOut) : ILogger<MqConsumerManagerService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && formatter(state, exception).Contains("尚未退出", StringComparison.Ordinal))
            {
                timedOut.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task ImmediateRetryReadsSavedChangesBeforeTheNextReconciliation()
    {
        const long activeId = 8_700_000_000_000_000_590;
        const long disabledId = activeId + 1;
        const long newId = activeId + 2;
        var directory = Directory.CreateTempSubdirectory("sdata-mq-retry-config-");
        try
        {
            await using var services = new ServiceCollection()
                .AddDbContext<DatabaseContext, SqliteDatabaseContext>(builder => builder.UseSqlite("Data Source=" + Path.Combine(directory.FullName, "test.db")))
                .BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            await using (var scope = scopes.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.EnsureCreatedAsync();
            }

            var options = new SystemOptions();
            var settings = new SystemSettingsProvider(options, scopes, new DefaultIdProvider(1),
                NullLogger<SystemSettingsProvider>.Instance);
            using var manager = new MqConsumerManagerService(settings,
                new SData.Store.IngestBuffer(new SData.Store.TuningState()), new MqLogDecoder(new SData.Ingest.Services.OtlpProtoParserService()),
                NullLogger<MqConsumerManagerService>.Instance);
            var entries = (Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>)typeof(MqConsumerManagerService)
                .GetField("_consumerEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
            entries["kafka"] = (_, token) => Task.Delay(Timeout.Infinite, token);

            try
            {
                await SaveAsync(CreateInstance(activeId, true), CreateInstance(disabledId, false));
                Assert.True(manager.RequestRetry(activeId));
                await manager.ReconcileAsync();
                Assert.True(manager.RequestRetry(activeId));
                Assert.False(manager.RequestRetry(disabledId));
                Assert.False(manager.RequestRetry(newId));

                await SaveAsync(CreateInstance(activeId, false), CreateInstance(disabledId, true), CreateInstance(newId, true));
                Assert.False(manager.RequestRetry(activeId));
                Assert.True(manager.RequestRetry(disabledId));
                Assert.True(manager.RequestRetry(newId));
                await manager.ReconcileAsync();
                Assert.False(manager.RequestRetry(activeId));
                Assert.True(manager.RequestRetry(newId));

                options.Mq = [CreateInstance(activeId, true)];
                await settings.SaveAsync(SettingKeys.Mq, "{", default);
                Assert.True(manager.RequestRetry(activeId));
                Assert.False(manager.RequestRetry(newId));
                options.Mq[0].Topics[0].Format = "xml";
                Assert.False(manager.RequestRetry(activeId));
                options.Mq[0].Topics.Add(new() { Name = "logs-fallback" });
                Assert.True(manager.RequestRetry(activeId));
                options.Mq[0].Enabled = false;
                Assert.False(manager.RequestRetry(activeId));
            }
            finally
            {
                await SaveAsync();
                await manager.ReconcileAsync();
            }

            Task SaveAsync(params MqInstanceOptions[] instances)
                => settings.SaveAsync(SettingKeys.Mq, JsonSerializer.Serialize(instances, SystemSettingsProvider.JsonOptions), default);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }

        static MqInstanceOptions CreateInstance(long id, bool enabled) => new()
        {
            Id = id, Enabled = enabled, BootstrapServers = "unused", Topics = [new() { Name = "logs" }],
        };
    }

    [Fact]
    public async Task ConcurrentRetrySignalsCarryPendingWorkIntoEachNextRound()
    {
        const long firstId = 8_700_000_000_000_000_600;
        const long secondId = firstId + 1;
        const long addedId = secondId + 1;
        var options = new SystemOptions { Mq = [Instance(firstId), Instance(secondId)] };
        using var manager = new MqConsumerManagerService(SystemSettingsProvider.FileOnly(options),
            new SData.Store.IngestBuffer(new SData.Store.TuningState()), new MqLogDecoder(new SData.Ingest.Services.OtlpProtoParserService()),
            NullLogger<MqConsumerManagerService>.Instance);
        var entries = (Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>)typeof(MqConsumerManagerService)
            .GetField("_consumerEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
        var started = new[] { Signal(), Signal() };
        var restarted = new[] { Signal(), Signal() };
        var firstStopping = Signal();
        var addedStarted = Signal();
        var releaseFirst = Signal();
        var secondRestartedAgain = Signal();
        var launches = new int[2];
        entries["kafka"] = async (instance, token) =>
        {
            if (instance.Id == addedId)
            {
                addedStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return;
            }

            var index = (int)(instance.Id - firstId);
            var generation = Interlocked.Increment(ref launches[index]);
            if (generation == 1 && index == 0)
            {
                using var registration = token.Register(() => firstStopping.TrySetResult());
                started[index].TrySetResult();
                await releaseFirst.Task;
                return;
            }

            if (generation == 1) started[index].TrySetResult();
            else if (generation == 2) restarted[index].TrySetResult();
            else if (index == 1) secondRestartedAgain.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };

        try
        {
            await manager.StartAsync(default);
            await Task.WhenAll(started.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(3));
            options.Mq = [Instance(firstId), Instance(secondId), Instance(addedId)];
            Assert.True(manager.RequestRetry(firstId));
            // The new consumer starts after this round has examined every running instance.
            await Task.WhenAll(firstStopping.Task, addedStarted.Task).WaitAsync(TimeSpan.FromSeconds(3));
            Parallel.For(0, 128, index => Assert.True(manager.RequestRetry(index % 2 == 0 ? firstId : secondId)));
            Assert.False(restarted[1].Task.IsCompleted);

            releaseFirst.SetResult();
            await Task.WhenAll(restarted.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(manager.RequestRetry(secondId));
            await secondRestartedAgain.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { 2, 3 }, launches);
        }
        finally
        {
            releaseFirst.TrySetResult();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await manager.StopAsync(stop.Token);
            MqRuntime.Remove(firstId);
            MqRuntime.Remove(secondId);
            MqRuntime.Remove(addedId);
        }

        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        static MqInstanceOptions Instance(long id) => new()
        {
            Id = id, Enabled = true, BootstrapServers = "unused", Topics = [new() { Name = "logs" }],
        };
    }

    [Fact]
    public async Task ImmediateRetryCoalescesRequestsAndNeverOverlapsConsumers()
    {
        var id = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var settings = new Settings(id);
        settings.Instance.Type = "kafka";
        settings.Instance.BootstrapServers = "unused";
        settings.Instance.Topics = [new() { Name = "logs" }];
        using var manager = new MqConsumerManagerService(settings,
            new SData.Store.IngestBuffer(new SystemOptions()), new MqLogDecoder(new SData.Ingest.Services.OtlpProtoParserService()),
            NullLogger<MqConsumerManagerService>.Instance);
        var entries = (Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>)typeof(MqConsumerManagerService)
            .GetField("_consumerEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!;
        var launched = 0;
        var active = 0;
        var maximum = 0;
        entries["kafka"] = async (_, token) =>
        {
            Interlocked.Increment(ref launched);
            var current = Interlocked.Increment(ref active);
            maximum = Math.Max(maximum, current);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Interlocked.Decrement(ref active); }
        };
        try
        {
            Assert.False(manager.RequestRetry(id + 1));
            Parallel.For(0, 20, _ => Assert.True(manager.RequestRetry(id)));
            await manager.ReconcileAsync();
            await WaitUntilAsync(() => Volatile.Read(ref launched) == 1);
            var firstSession = Session();
            await manager.ReconcileAsync();
            Assert.Equal(firstSession, Session());

            Parallel.For(0, 20, _ => Assert.True(manager.RequestRetry(id)));
            await Task.WhenAll(manager.ReconcileAsync(), manager.ReconcileAsync());
            await WaitUntilAsync(() => Volatile.Read(ref launched) == 2);
            Assert.Equal(2, launched);
            Assert.Equal(1, maximum);

            Assert.True(manager.RequestRetry(id));
            settings.Instance.Enabled = false;
            await manager.ReconcileAsync();
            Assert.Equal("disabled", MqRuntime.Snapshot().Single(item => item.InstanceId == id).State);
            settings.Instance.Enabled = true;
            await manager.ReconcileAsync();
            await WaitUntilAsync(() => Volatile.Read(ref launched) == 3);
            var resumedSession = Session();
            await manager.ReconcileAsync();
            Assert.Equal(resumedSession, Session());
        }
        finally
        {
            settings.Instance.Enabled = false;
            await manager.ReconcileAsync();
            MqRuntime.Remove(id);
            MqRetry.Remove(id);
        }

        string Session() => MqRuntime.Snapshot().Single(item => item.InstanceId == id).SessionId;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private sealed class Sender : INotificationSender
    {
        public List<NotificationMessage> Messages { get; } = [];

        public List<(long ChannelId, NotificationMessage Message)> Deliveries { get; } = [];
        public Func<long, Task>? BeforeSendAsync { get; set; }

        public async Task<NotificationSendResult> SendAsync(long channelId, NotificationMessage message, CancellationToken token)
        {
            if (BeforeSendAsync != null) await BeforeSendAsync(channelId);
            Messages.Add(message);
            Deliveries.Add((channelId, message));
            return new NotificationSendResult(false, "fake delivery failure");
        }
    }

    private sealed class Settings(long id) : ISystemSettingsProvider
    {
        public MqInstanceOptions Instance { get; } = new() { Id = id, Name = "fake consumer", Enabled = true, AlertsEnabled = true, NotificationChannelIds = ["1"] };
        public Action? BeforeReadMqInstances { get; set; }

        public List<MqInstanceOptions> GetMqInstances()
        {
            BeforeReadMqInstances?.Invoke();
            return [Instance];
        }
        public DuckDbSettings GetDuckDb() => new();
        public RuntimeSettings GetRuntime() => new();
        public S3Options GetS3() => new();
        public RetentionPlanOptions GetRetention() => new();
        public CompressionOptions GetCompression() => new();
        public OtlpOptions GetOtlp() => new();
        public Task SaveAsync(string key, string json, CancellationToken token) => throw new NotSupportedException();
    }
}
