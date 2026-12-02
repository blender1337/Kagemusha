using Kagemusha.Models;

namespace Kagemusha.Services;

public static class RulePresetsService
{
    public static List<RoutingRule> GetYouTubePreset() =>
        new()
        {
            new RoutingRule { Enabled = true, Type = RuleType.Geosite, Value = "youtube", Action = RuleAction.Proxy }
        };

    public static List<RoutingRule> GetDiscordPreset() =>
        new()
        {
            new RoutingRule { Enabled = true, Type = RuleType.ProcessName, Value = "Discord.exe", Action = RuleAction.Proxy },
            new RoutingRule { Enabled = true, Type = RuleType.DomainSuffix, Value = "discord.com", Action = RuleAction.Proxy },
            new RoutingRule { Enabled = true, Type = RuleType.DomainSuffix, Value = "discord.gg", Action = RuleAction.Proxy }
        };

    public static List<RoutingRule> GetAiPreset() =>
        new()
        {
            new RoutingRule { Enabled = true, Type = RuleType.DomainSuffix, Value = "claude.ai", Action = RuleAction.Proxy },
            new RoutingRule { Enabled = true, Type = RuleType.DomainSuffix, Value = "openai.com", Action = RuleAction.Proxy },
            new RoutingRule { Enabled = true, Type = RuleType.DomainSuffix, Value = "chatgpt.com", Action = RuleAction.Proxy },
            new RoutingRule { Enabled = true, Type = RuleType.ProcessName, Value = "Cursor.exe", Action = RuleAction.Proxy },
            new RoutingRule { Enabled = true, Type = RuleType.ProcessName, Value = "ChatGPT.exe", Action = RuleAction.Proxy }
        };

    public static List<RoutingRule> GetGamesDirectPreset() =>
        new()
        {
            new RoutingRule { Enabled = true, Type = RuleType.ProcessName, Value = "cs2.exe", Action = RuleAction.Direct },
            new RoutingRule { Enabled = true, Type = RuleType.ProcessName, Value = "REPO.exe", Action = RuleAction.Direct },
            new RoutingRule { Enabled = true, Type = RuleType.ProcessName, Value = "steam.exe", Action = RuleAction.Direct }
        };

    public static List<RoutingRule> GetTelegramPreset() =>
        new()
        {
            new RoutingRule { Enabled = true, Type = RuleType.ProcessName, Value = "Telegram.exe", Action = RuleAction.Proxy },
            new RoutingRule { Enabled = true, Type = RuleType.ProcessName, Value = "AyuGram.exe", Action = RuleAction.Proxy },
            new RoutingRule { Enabled = true, Type = RuleType.Geosite, Value = "telegram", Action = RuleAction.Proxy }
        };
}
