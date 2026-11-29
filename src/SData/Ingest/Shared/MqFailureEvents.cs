namespace SData.Ingest;

/// <summary>有界合并事件，不保存载荷；通知故障不阻塞消费.</summary>
public record MqFailureEvent(long InstanceId, string Topic, string Stage, string Code, string Reason, DateTimeOffset At, long Count = 1);

public static class MqFailureEvents
{
    private static readonly Dictionary<(long, string), MqFailureEvent> Pending = new();
    private static readonly object Gate = new();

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
            else if (Pending.Count < 2048)
            {
                Pending[key] = item;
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

            var result = new List<MqFailureEvent>(Math.Min(maximum, Pending.Count));
            foreach (var (key, item) in Pending)
            {
                result.Add(item);
                Pending.Remove(key);
                if (result.Count == maximum)
                {
                    break;
                }
            }

            return result;
        }
    }
}
