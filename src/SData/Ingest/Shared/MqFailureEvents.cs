namespace SData.Ingest;

/// <summary>有界合并事件，不保存载荷；通知故障不阻塞消费.</summary>
public record MqFailureEvent(long InstanceId, string Topic, string Stage, string Code, string Reason, DateTimeOffset At, long Count = 1);

public static class MqFailureEvents
{
    private const int Capacity = 2048;
    private static readonly Dictionary<(long, string), MqFailureEvent> Pending = new();
    private static readonly Queue<(long, string)> Order = new();
    private static readonly object Gate = new();

    internal static bool HasPending
    {
        get
        {
            lock (Gate)
            {
                return Order.Count != 0;
            }
        }
    }

    public static void Publish(MqFailureEvent item) => TryPublish(item);

    internal static bool TryPublish(MqFailureEvent item)
    {
        lock (Gate)
        {
            var key = (item.InstanceId, item.Topic);
            if (Pending.TryGetValue(key, out var previous))
            {
                Pending[key] = item with { Count = previous.Count + item.Count };
            }
            else if (Pending.Count < Capacity)
            {
                Pending.Add(key, item);
                Order.Enqueue(key);
            }
            else
            {
                return false;
            }

            return true;
        }
    }

    public static IReadOnlyList<MqFailureEvent> Drain(int maximum = 100)
    {
        lock (Gate)
        {
            if (maximum <= 0 || Pending.Count == 0)
            {
                return [];
            }

            var result = new MqFailureEvent[Math.Min(maximum, Pending.Count)];
            for (var index = 0; index < result.Length; index++)
            {
                // Each queued key has one pending entry, maintained under the same lock.
                Pending.Remove(Order.Dequeue(), out var item);
                result[index] = item!;
            }

            return result;
        }
    }
}
