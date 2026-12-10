using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ThreadOptimization.Models;

// 明确指定使用 WPF 的 Color 类型，避免与 System.Drawing.Color 冲突
using Color = System.Windows.Media.Color;

namespace ThreadOptimization.Converters;

/// <summary>
/// 布尔值转可见性转换器（支持布尔、数值 > 0、非空字符串及对象检查）
/// </summary>
public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool boolValue = value switch
        {
            bool b => b,
            int i => i > 0,
            long l => l > 0,
            double d => d > 0,
            float f => f > 0,
            string s => !string.IsNullOrEmpty(s),
            not null => true,
            _ => false
        };
        
        bool invert = parameter?.ToString() == "Invert";
        return (boolValue != invert) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is Visibility visibility)
        {
            return visibility == Visibility.Visible;
        }
        return false;
    }
}

/// <summary>
/// 布尔值取反转换器（用于 IsEnabled 等布尔属性）
/// </summary>
public class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is bool b ? !b : true;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is bool b ? !b : false;
    }
}

/// <summary>
/// 核心类型转颜色转换器
/// </summary>
public class CoreTypeToColorConverter : IValueConverter
{
    private static readonly SolidColorBrush PCoreBrush = CreateFrozenBrush(0, 122, 255);      // #007AFF
    private static readonly SolidColorBrush ECoreBrush = CreateFrozenBrush(48, 209, 88);      // #30D158
    private static readonly SolidColorBrush VCacheBrush = CreateFrozenBrush(255, 159, 10);    // #FF9F0A
    private static readonly SolidColorBrush StandardBrush = CreateFrozenBrush(191, 90, 242);  // #BF5AF2
    private static readonly SolidColorBrush UnknownBrush = CreateFrozenBrush(174, 174, 178);  // #AEAEB2
    private static readonly SolidColorBrush GrayBrush = CreateFrozenBrush(Colors.Gray);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b) =>
        CreateFrozenBrush(Color.FromRgb(r, g, b));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is CoreType coreType)
        {
            return coreType switch
            {
                CoreType.PCore => PCoreBrush,
                CoreType.ECore => ECoreBrush,
                CoreType.VCache => VCacheBrush,
                CoreType.Standard => StandardBrush,
                _ => UnknownBrush
            };
        }
        return GrayBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// 核心选中状态转背景色转换器（适配暗色通透玻璃风格）
/// </summary>
public class CoreSelectedToBackgroundConverter : IMultiValueConverter
{
    private static readonly SolidColorBrush PCoreBrush = CreateFrozenBrush(56, 189, 248);      // #38BDF8 清透天青
    private static readonly SolidColorBrush ECoreBrush = CreateFrozenBrush(34, 197, 94);       // #22C55E 翡翠绿
    private static readonly SolidColorBrush VCacheBrush = CreateFrozenBrush(245, 158, 11);     // #F59E0B 琥珀金
    private static readonly SolidColorBrush StandardBrush = CreateFrozenBrush(168, 85, 247);   // #A855F7 丁香紫
    private static readonly SolidColorBrush UnknownBrush = CreateFrozenBrush(228, 228, 231);   // #E4E4E7 极简银白
    private static readonly SolidColorBrush UnselectedBrush = CreateFrozenBrush(Color.FromRgb(31, 31, 36));

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b) =>
        CreateFrozenBrush(Color.FromRgb(r, g, b));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2 && values[0] is bool isSelected && values[1] is CoreType coreType)
        {
            if (isSelected)
            {
                return coreType switch
                {
                    CoreType.PCore => PCoreBrush,
                    CoreType.ECore => ECoreBrush,
                    CoreType.VCache => VCacheBrush,
                    CoreType.Standard => StandardBrush,
                    _ => UnknownBrush
                };
            }
            return UnselectedBrush;
        }
        return UnselectedBrush;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// 核心选中状态转前景色转换器（适配暗色通透玻璃风格）
/// </summary>
public class CoreSelectedToForegroundConverter : IValueConverter
{
    private static readonly SolidColorBrush SelectedBrush = CreateFrozenBrush(Color.FromRgb(9, 9, 11));
    private static readonly SolidColorBrush UnselectedBrush = CreateFrozenBrush(Color.FromRgb(161, 161, 170));
    private static readonly SolidColorBrush FallbackBrush = CreateFrozenBrush(Color.FromRgb(228, 228, 231));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool isSelected)
        {
            return isSelected ? SelectedBrush : UnselectedBrush;
        }
        return FallbackBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// 应用状态转颜色转换器
/// </summary>
public class AppStatusToColorConverter : IValueConverter
{
    private static readonly SolidColorBrush RunningBrush = CreateFrozenBrush(Color.FromRgb(34, 197, 94));    // #22C55E
    private static readonly SolidColorBrush ErrorBrush = CreateFrozenBrush(Color.FromRgb(239, 68, 68));      // #EF4444
    private static readonly SolidColorBrush StandbyBrush = CreateFrozenBrush(Color.FromRgb(113, 113, 122));  // #71717A
    private static readonly SolidColorBrush GrayBrush = CreateFrozenBrush(Color.FromRgb(113, 113, 122));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is AppStatus status)
        {
            return status switch
            {
                AppStatus.Running => RunningBrush,
                AppStatus.Error => ErrorBrush,
                _ => StandbyBrush
            };
        }
        return GrayBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// 绑定模式枚举转换器
/// </summary>
public class BindingModeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is Models.BindingMode mode && parameter is string targetMode)
        {
            return mode.ToString() == targetMode;
        }
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool isChecked && isChecked && parameter is string targetMode)
        {
            return Enum.Parse<Models.BindingMode>(targetMode);
        }
        return System.Windows.Data.Binding.DoNothing;
    }
}

/// <summary>
/// 进程优先级转中文转换器
/// </summary>
public class PriorityToChineseConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is ProcessPriorityLevel priority)
        {
            return priority switch
            {
                ProcessPriorityLevel.Idle => "空闲",
                ProcessPriorityLevel.BelowNormal => "低于正常",
                ProcessPriorityLevel.Normal => "正常",
                ProcessPriorityLevel.AboveNormal => "高于正常",
                ProcessPriorityLevel.High => "高",
                ProcessPriorityLevel.RealTime => "实时",
                _ => priority.ToString()
            };
        }
        return value?.ToString() ?? "";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// CPU 厂商转可见性转换器
/// </summary>
public class VendorToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is CpuVendor vendor && parameter is string targetVendor)
        {
            bool match = vendor.ToString().Equals(targetVendor, StringComparison.OrdinalIgnoreCase);
            return match ? Visibility.Visible : Visibility.Collapsed;
        }
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// 规则匹配类型转语义颜色画刷
/// </summary>
public class RuleMatchTypeToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush NameBrush = CreateFrozenBrush(56, 189, 248);     // #38BDF8
    private static readonly SolidColorBrush KeywordBrush = CreateFrozenBrush(168, 85, 247);  // #A855F7
    private static readonly SolidColorBrush PathBrush = CreateFrozenBrush(245, 158, 11);     // #F59E0B
    private static readonly SolidColorBrush TitleBrush = CreateFrozenBrush(244, 114, 182);   // #F472B6
    private static readonly SolidColorBrush RegexBrush = CreateFrozenBrush(251, 113, 133);   // #FB7185
    private static readonly SolidColorBrush MatchBrush = CreateFrozenBrush(148, 163, 184);   // #94A3B8

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is RuleMatchType type ? type switch
        {
            RuleMatchType.ProcessName => NameBrush,
            RuleMatchType.ProcessKeyword => KeywordBrush,
            RuleMatchType.ProcessPath => PathBrush,
            RuleMatchType.WindowTitle => TitleBrush,
            RuleMatchType.ProcessRegex => RegexBrush,
            _ => MatchBrush
        } : MatchBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotImplementedException();
}

/// <summary>
/// 规则策略组转语义颜色画刷
/// </summary>
public class RulePolicyToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush GameBoostBrush = CreateFrozenBrush(45, 212, 191);   // #2DD4BF 青翠
    private static readonly SolidColorBrush LockPCoreBrush = CreateFrozenBrush(56, 189, 248);   // #38BDF8 天青
    private static readonly SolidColorBrush EfficiencyBrush = CreateFrozenBrush(74, 222, 128);  // #4ADE80 翡翠
    private static readonly SolidColorBrush FullPowerBrush = CreateFrozenBrush(192, 132, 252);  // #C084FC 丁香
    private static readonly SolidColorBrush DefaultBrush = CreateFrozenBrush(113, 113, 122);    // #71717A 中性灰

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is RulePolicyType policy ? policy switch
        {
            RulePolicyType.GameBoost => GameBoostBrush,
            RulePolicyType.LockPCore => LockPCoreBrush,
            RulePolicyType.Efficiency => EfficiencyBrush,
            RulePolicyType.FullPower => FullPowerBrush,
            _ => DefaultBrush
        } : DefaultBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotImplementedException();
}

/// <summary>
/// 规则匹配类型转中文说明
/// </summary>
public class RuleMatchTypeToChineseConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RuleMatchType type ? RoutingRule.FormatMatchTypeFriendly(type) : value?.ToString() ?? "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotImplementedException();
}

/// <summary>
/// 规则策略组转中文名称
/// </summary>
public class RulePolicyToChineseConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RulePolicyType policy ? RoutingRule.FormatPolicyDisplayName(policy) : value?.ToString() ?? "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotImplementedException();
}
