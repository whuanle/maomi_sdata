using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using SData.Infra.Configuration;

namespace SData.Ingest.Consumers;

/// <summary>
/// 消费规则匹配：精确优先，其次最长前缀；比较区分大小写.
/// </summary>
public static class MqTopicMatcher
{
    /// <summary>选择实际主题命中的唯一规则.</summary>
    public static MqTopicOptions? Match(IEnumerable<MqTopicOptions> rules, string name)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules is List<MqTopicOptions> configuredRules)
        {
            return MatchConfiguredRules(configuredRules, name);
        }

        MqTopicOptions? longestPrefix = null;
        foreach (var rule in rules)
        {
            if (CheckRule(rule, name, ref longestPrefix))
            {
                return rule;
            }
        }

        return longestPrefix;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static MqTopicOptions? MatchConfiguredRules(List<MqTopicOptions> rules, string name)
    {
        MqTopicOptions? longestPrefix = null;
        foreach (var rule in rules)
        {
            if (CheckRule(rule, name, ref longestPrefix))
            {
                return rule;
            }
        }

        return longestPrefix;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CheckRule(MqTopicOptions rule, string name, ref MqTopicOptions? longestPrefix)
    {
        if (rule.MatchMode == "exact")
        {
            return string.Equals(rule.Name, name, StringComparison.Ordinal);
        }

        if (rule.MatchMode == "prefix" && name.StartsWith(rule.Name, StringComparison.Ordinal)
            && (longestPrefix == null || rule.Name.Length > longestPrefix.Name.Length))
        {
            longestPrefix = rule;
        }

        return false;
    }

    /// <summary>Kafka 的 librdkafka 订阅表达式（仅前缀使用正则）.</summary>
    public static string KafkaSubscription(MqTopicOptions rule)
    {
        return rule.MatchMode == "prefix" ? "^" + Regex.Escape(rule.Name) + ".*" : rule.Name;
    }

    /// <summary>复制规则并记录真实来源，避免修改配置快照.</summary>
    public static MqTopicOptions ForTopic(MqTopicOptions rule, string name)
    {
        return new MqTopicOptions
        {
            Name = name,
            MatchMode = rule.MatchMode,
            Format = rule.Format,
            Service = rule.Service,
            Severity = rule.Severity,
            Parser = rule.Parser,
        };
    }
}
