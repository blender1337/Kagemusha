using System.IO;
using System.Text.Json;
using Kagemusha.Models;

namespace Kagemusha.Services;

public static class RuleImportService
{
    public static List<RoutingRule> ImportFromFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return new List<RoutingRule>();
        }

        string content = File.ReadAllText(filePath);
        return ImportFromContent(content);
    }

    public static List<RoutingRule> ImportFromContent(string content)
    {
        var rules = new List<RoutingRule>();
        if (string.IsNullOrWhiteSpace(content))
        {
            return rules;
        }

        string trimmed = content.Trim();
        IEnumerable<string> lines;

        if (trimmed.StartsWith("["))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(trimmed);
                lines = parsed ?? new List<string>();
            }
            catch
            {
                lines = trimmed.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            }
        }
        else
        {
            lines = trimmed.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        }

        foreach (string line in lines)
        {
            RoutingRule? rule = ParseClashRuleLine(line);
            if (rule != null)
            {
                rules.Add(rule);
            }
        }

        return rules;
    }

    public static void ExportToFile(string filePath, IEnumerable<RoutingRule> rules)
    {
        var lines = new List<string>();
        foreach (RoutingRule rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Value))
            {
                continue;
            }

            string typeStr = rule.Type switch
            {
                RuleType.ProcessName => "PROCESS-NAME",
                RuleType.DomainSuffix => "DOMAIN-SUFFIX",
                RuleType.DomainKeyword => "DOMAIN-KEYWORD",
                RuleType.Geosite => "GEOSITE",
                RuleType.IpCidr => "IP-CIDR",
                _ => "DOMAIN-SUFFIX"
            };

            string actionStr = rule.Action switch
            {
                RuleAction.Proxy => "Proxy",
                RuleAction.Direct => "DIRECT",
                RuleAction.Block => "REJECT",
                _ => "Proxy"
            };

            lines.Add($"{typeStr},{rule.Value.Trim()},{actionStr}");
        }

        string json = JsonSerializer.Serialize(lines);
        File.WriteAllText(filePath, json);
    }

    public static RoutingRule? ParseClashRuleLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        string clean = line.Trim().TrimStart('-', ' ');
        if (clean.StartsWith("#") || clean.StartsWith("//"))
        {
            return null;
        }

        string[] parts = clean.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 3)
        {
            return null;
        }

        RuleType? type = parts[0].ToUpperInvariant() switch
        {
            "PROCESS-NAME" => RuleType.ProcessName,
            "DOMAIN-SUFFIX" or "DOMAIN" => RuleType.DomainSuffix,
            "DOMAIN-KEYWORD" => RuleType.DomainKeyword,
            "GEOSITE" => RuleType.Geosite,
            "IP-CIDR" or "IP-CIDR6" => RuleType.IpCidr,
            _ => null
        };

        if (type == null || string.IsNullOrWhiteSpace(parts[1]))
        {
            return null;
        }

        RuleAction? action = parts[2].ToUpperInvariant() switch
        {
            "PROXY" => RuleAction.Proxy,
            "DIRECT" => RuleAction.Direct,
            "REJECT" or "BLOCK" => RuleAction.Block,
            _ => null
        };

        if (action == null)
        {
            return null;
        }

        return new RoutingRule
        {
            Enabled = true,
            Type = type.Value,
            Value = parts[1].Trim(),
            Action = action.Value
        };
    }

    public static int MergeRules(List<RoutingRule> target, IEnumerable<RoutingRule> incoming)
    {
        var existingKeys = new HashSet<string>(
            target.Select(r => BuildRuleKey(r.Type, r.Value)),
            StringComparer.OrdinalIgnoreCase);

        int added = 0;
        foreach (RoutingRule rule in incoming)
        {
            if (string.IsNullOrWhiteSpace(rule.Value))
            {
                continue;
            }

            string key = BuildRuleKey(rule.Type, rule.Value);
            if (existingKeys.Add(key))
            {
                target.Add(new RoutingRule
                {
                    Enabled = rule.Enabled,
                    Type = rule.Type,
                    Value = rule.Value.Trim(),
                    Action = rule.Action
                });
                added++;
            }
        }

        return added;
    }

    private static string BuildRuleKey(RuleType type, string value) => $"{type}:{value.Trim()}";
}
