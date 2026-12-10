using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ThreadOptimization.Models;

/// <summary>
/// 规则匹配类型（类 Clash 顺序分流语义）
/// </summary>
public enum RuleMatchType
{
    ProcessName,
    ProcessKeyword,
    ProcessPath,
    WindowTitle,
    ProcessRegex,
    MatchAll
}

/// <summary>
/// 规则命中后的 CPU 调度策略组
/// </summary>
public enum RulePolicyType
{
    GameBoost,
    LockPCore,
    Efficiency,
    FullPower,
    SystemDefault
}

/// <summary>
/// 单条 CPU 线程分流规则
/// </summary>
public partial class RoutingRule : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    private int _orderIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchTypeToken))]
    [NotifyPropertyChangedFor(nameof(MatchTypeBadgeText))]
    [NotifyPropertyChangedFor(nameof(DisplayPattern))]
    private RuleMatchType _matchType = RuleMatchType.ProcessName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayPattern))]
    private string _pattern = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PolicyToken))]
    [NotifyPropertyChangedFor(nameof(PolicyDisplayName))]
    private RulePolicyType _policy = RulePolicyType.GameBoost;

    [ObservableProperty]
    private bool _isEnabled = true;

    [ObservableProperty]
    private string _note = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHits))]
    [NotifyPropertyChangedFor(nameof(HitCountText))]
    private int _matchedCount;

    public string OrderText => $"#{OrderIndex:D2}";
    public bool HasHits => MatchedCount > 0;
    public string HitCountText => MatchedCount > 0 ? $"{MatchedCount} 命中" : "";
    public string DisplayPattern => MatchType == RuleMatchType.MatchAll ? "其余所有用户进程" : Pattern;

    public string MatchTypeToken => FormatMatchTypeToken(MatchType);
    public string PolicyToken => FormatPolicyToken(Policy);

    public string MatchTypeBadgeText => MatchType switch
    {
        RuleMatchType.ProcessName => "PROCESS-NAME",
        RuleMatchType.ProcessKeyword => "KEYWORD",
        RuleMatchType.ProcessPath => "PATH",
        RuleMatchType.WindowTitle => "WINDOW",
        RuleMatchType.ProcessRegex => "REGEX",
        RuleMatchType.MatchAll => "MATCH",
        _ => "PROCESS-NAME"
    };

    public string PolicyDisplayName => FormatPolicyDisplayName(Policy);

    partial void OnOrderIndexChanged(int value) => OnPropertyChanged(nameof(OrderText));

    /// <summary>
    /// 序列化为单行 Clash 风格 YAML 规则
    /// </summary>
    public string ToYamlLine()
    {
        var prefix = IsEnabled ? "  - " : "  # - ";
        var body = MatchType == RuleMatchType.MatchAll
            ? $"MATCH,{PolicyToken}"
            : $"{MatchTypeToken},{Pattern},{PolicyToken}";

        return string.IsNullOrWhiteSpace(Note)
            ? $"{prefix}{body}"
            : $"{prefix}{body}  # {Note}";
    }

    public static string FormatMatchTypeToken(RuleMatchType type) => type switch
    {
        RuleMatchType.ProcessName => "PROCESS-NAME",
        RuleMatchType.ProcessKeyword => "PROCESS-KEYWORD",
        RuleMatchType.ProcessPath => "PROCESS-PATH",
        RuleMatchType.WindowTitle => "WINDOW-TITLE",
        RuleMatchType.ProcessRegex => "PROCESS-REGEX",
        RuleMatchType.MatchAll => "MATCH",
        _ => "PROCESS-NAME"
    };

    public static string FormatMatchTypeFriendly(RuleMatchType type) => type switch
    {
        RuleMatchType.ProcessName => "进程名精确",
        RuleMatchType.ProcessKeyword => "进程关键词",
        RuleMatchType.ProcessPath => "路径包含",
        RuleMatchType.WindowTitle => "窗口标题",
        RuleMatchType.ProcessRegex => "正则表达式",
        RuleMatchType.MatchAll => "兜底匹配",
        _ => type.ToString()
    };

    public static string FormatPolicyToken(RulePolicyType policy) => policy switch
    {
        RulePolicyType.GameBoost => "GAME_BOOST",
        RulePolicyType.LockPCore => "LOCK_PCORE",
        RulePolicyType.Efficiency => "EFFICIENCY",
        RulePolicyType.FullPower => "FULL_POWER",
        RulePolicyType.SystemDefault => "SYSTEM_DEFAULT",
        _ => "SYSTEM_DEFAULT"
    };

    public static string FormatPolicyDisplayName(RulePolicyType policy) => policy switch
    {
        RulePolicyType.GameBoost => "游戏加速",
        RulePolicyType.LockPCore => "硬锁性能核",
        RulePolicyType.Efficiency => "省电后台",
        RulePolicyType.FullPower => "满血性能",
        RulePolicyType.SystemDefault => "系统默认",
        _ => "系统默认"
    };

    public static bool TryParseMatchType(string token, out RuleMatchType type)
    {
        switch (token.Trim().ToUpperInvariant())
        {
            case "PROCESS-NAME":
            case "PROCESS":
                type = RuleMatchType.ProcessName;
                return true;
            case "PROCESS-KEYWORD":
            case "KEYWORD":
                type = RuleMatchType.ProcessKeyword;
                return true;
            case "PROCESS-PATH":
            case "PATH":
                type = RuleMatchType.ProcessPath;
                return true;
            case "WINDOW-TITLE":
            case "WINDOW":
                type = RuleMatchType.WindowTitle;
                return true;
            case "PROCESS-REGEX":
            case "REGEX":
                type = RuleMatchType.ProcessRegex;
                return true;
            case "MATCH":
                type = RuleMatchType.MatchAll;
                return true;
            default:
                type = RuleMatchType.ProcessName;
                return false;
        }
    }

    public static bool TryParsePolicy(string token, out RulePolicyType policy)
    {
        switch (token.Trim().ToUpperInvariant())
        {
            case "GAME_BOOST":
            case "GAMING":
            case "游戏加速":
                policy = RulePolicyType.GameBoost;
                return true;
            case "LOCK_PCORE":
            case "PCORE_LOCK":
            case "硬锁性能核":
                policy = RulePolicyType.LockPCore;
                return true;
            case "EFFICIENCY":
            case "ECO":
            case "POWERSAVE":
            case "省电后台":
                policy = RulePolicyType.Efficiency;
                return true;
            case "FULL_POWER":
            case "ALL":
            case "PRODUCTIVITY":
            case "满血性能":
                policy = RulePolicyType.FullPower;
                return true;
            case "SYSTEM_DEFAULT":
            case "DIRECT":
            case "DEFAULT":
            case "系统默认":
                policy = RulePolicyType.SystemDefault;
                return true;
            default:
                policy = RulePolicyType.SystemDefault;
                return false;
        }
    }

    /// <summary>
    /// 导出整套规则为类 Clash YAML 文本
    /// </summary>
    public static string SerializeToYaml(IEnumerable<RoutingRule> rules)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Thread Optimization CPU 分流规则（自上而下匹配，命中首条即生效）");
        sb.AppendLine("# 类型: PROCESS-NAME | PROCESS-KEYWORD | PROCESS-PATH | WINDOW-TITLE");
        sb.AppendLine("#       PROCESS-REGEX | MATCH");
        sb.AppendLine("# 策略: GAME_BOOST | LOCK_PCORE | EFFICIENCY | FULL_POWER | SYSTEM_DEFAULT");
        sb.AppendLine("rules:");
        foreach (var rule in rules)
        {
            sb.AppendLine(rule.ToYamlLine());
        }
        return sb.ToString();
    }

    /// <summary>
    /// 严格解析 YAML 规则文本（格式有误直接返回精确行号错误）
    /// </summary>
    public static bool TryParseYaml(string yamlText, out List<RoutingRule> rules, out string? errorMessage)
    {
        rules = new List<RoutingRule>();
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(yamlText))
        {
            errorMessage = "规则内容不能为空";
            return false;
        }

        var lines = yamlText.Replace("\r\n", "\n").Split('\n');
        int order = 1;

        for (int i = 0; i < lines.Length; i++)
        {
            int lineNum = i + 1;
            var rawLine = lines[i].Trim();
            if (string.IsNullOrEmpty(rawLine)) continue;
            if (rawLine.Equals("rules:", StringComparison.OrdinalIgnoreCase)) continue;

            // 支持以 `# - ` 注释掉的禁用规则保留解析，其余普通 `#` 注释直接跳过
            bool isEnabled = true;
            string effective = rawLine;
            if (rawLine.StartsWith("#"))
            {
                var afterHash = rawLine[1..].TrimStart();
                if (afterHash.StartsWith("- "))
                {
                    isEnabled = false;
                    effective = afterHash;
                }
                else
                {
                    continue;
                }
            }

            if (effective.StartsWith("- "))
            {
                effective = effective[2..].Trim();
            }

            // 提取行尾备注 `# note`
            string note = string.Empty;
            int commentIdx = effective.IndexOf(" #", StringComparison.Ordinal);
            if (commentIdx >= 0)
            {
                note = effective[(commentIdx + 2)..].Trim();
                effective = effective[..commentIdx].Trim();
            }

            // 去除可能包裹整行的引号
            if ((effective.StartsWith('\'') && effective.EndsWith('\'')) ||
                (effective.StartsWith('"') && effective.EndsWith('"')))
            {
                effective = effective[1..^1].Trim();
            }

            if (string.IsNullOrEmpty(effective)) continue;

            var parts = effective.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
            {
                errorMessage = $"第 {lineNum} 行格式错误：应为 TYPE,PATTERN,POLICY 或 MATCH,POLICY";
                return false;
            }

            if (!TryParseMatchType(parts[0], out var matchType))
            {
                errorMessage = $"第 {lineNum} 行不支持的规则类型「{parts[0]}」";
                return false;
            }

            string pattern;
            string policyToken;
            if (matchType == RuleMatchType.MatchAll)
            {
                pattern = string.Empty;
                policyToken = parts[1];
            }
            else
            {
                if (parts.Length < 3)
                {
                    errorMessage = $"第 {lineNum} 行缺少策略字段：应为 {parts[0]},匹配内容,策略";
                    return false;
                }
                // 兼容匹配路径或标题中可能出现逗号：最后一段为策略，中间段拼回 pattern
                policyToken = parts[^1];
                pattern = string.Join(",", parts[1..^1]).Trim();
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    errorMessage = $"第 {lineNum} 行匹配目标不能为空";
                    return false;
                }

                if (matchType == RuleMatchType.ProcessRegex)
                {
                    try
                    {
                        _ = new Regex(pattern, RegexOptions.IgnoreCase);
                    }
                    catch (ArgumentException ex)
                    {
                        errorMessage = $"第 {lineNum} 行正则表达式无效：{ex.Message}";
                        return false;
                    }
                }
            }

            if (!TryParsePolicy(policyToken, out var policy))
            {
                errorMessage = $"第 {lineNum} 行不支持的策略「{policyToken}」";
                return false;
            }

            rules.Add(new RoutingRule
            {
                OrderIndex = order++,
                MatchType = matchType,
                Pattern = pattern,
                Policy = policy,
                IsEnabled = isEnabled,
                Note = note
            });
        }

        if (rules.Count == 0)
        {
            errorMessage = "未解析到任何有效规则行";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 内置推荐开箱规则集（避免空页，可直接启用或按需增删）
    /// </summary>
    public static List<RoutingRule> CreateDefaultRules()
    {
        var defaults = new List<RoutingRule>
        {
            new() { MatchType = RuleMatchType.ProcessKeyword, Pattern = "Win64-Shipping", Policy = RulePolicyType.GameBoost, Note = "虚幻引擎游戏" },
            new() { MatchType = RuleMatchType.ProcessPath, Pattern = @"steamapps\common", Policy = RulePolicyType.GameBoost, Note = "Steam 游戏目录" },
            new() { MatchType = RuleMatchType.ProcessName, Pattern = "cs2", Policy = RulePolicyType.LockPCore, Note = "CS2 硬锁性能核" },
            new() { MatchType = RuleMatchType.ProcessName, Pattern = "League of Legends", Policy = RulePolicyType.GameBoost, Note = "英雄联盟对局" },
            new() { MatchType = RuleMatchType.ProcessName, Pattern = "chrome", Policy = RulePolicyType.Efficiency, Note = "浏览器后台节能" },
            new() { MatchType = RuleMatchType.ProcessName, Pattern = "msedge", Policy = RulePolicyType.Efficiency, Note = "Edge 后台节能" },
            new() { MatchType = RuleMatchType.ProcessName, Pattern = "cloudmusic", Policy = RulePolicyType.Efficiency, Note = "音乐播放放能效核" },
            new() { MatchType = RuleMatchType.ProcessName, Pattern = "QQ", Policy = RulePolicyType.Efficiency, Note = "聊天软件放能效核" },
            new() { MatchType = RuleMatchType.ProcessName, Pattern = "WeChat", Policy = RulePolicyType.Efficiency, Note = "微信放能效核" },
            new() { MatchType = RuleMatchType.MatchAll, Pattern = string.Empty, Policy = RulePolicyType.SystemDefault, Note = "其余进程保持系统默认" }
        };

        for (int i = 0; i < defaults.Count; i++)
        {
            defaults[i].OrderIndex = i + 1;
        }

        return defaults;
    }
}
