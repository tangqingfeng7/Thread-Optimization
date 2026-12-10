using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ThreadOptimization.Models;
using ThreadOptimization.Services;
using ThreadOptimization.Views;
using Microsoft.Win32;

using Application = System.Windows.Application;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace ThreadOptimization.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly CpuService _cpuService;
    private readonly ProcessService _processService;
    private readonly AffinityService _affinityService;
    private readonly GameService _gameService;
    private readonly NumaService _numaService;
    private readonly RuleEngineService _ruleEngineService;
    private readonly DispatcherTimer _autoScanTimer;
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _miniTelemetryTimer;
    private readonly List<WeakReference<CpuCore>> _subscribedCores = new(); // 跟踪订阅的核心
    private AppConfig _config;
    private bool _isBatchUpdatingCores;
    private bool _isInitializing = true;

    [ObservableProperty]
    private CpuInfo? _cpuInfo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CpuDisplayName))]
    private string _cpuName = "检测中...";

    public string CpuDisplayName => FormatCompactCpuName(CpuName);

    public int MiniMatrixColumns
    {
        get
        {
            int count = Cores.Count;
            if (count <= 0) return 8;
            if (count >= 8 && count % 8 == 0) return 8;
            if (count >= 10 && count % 10 == 0) return 10;
            if (count >= 6 && count % 6 == 0) return 6;
            return Math.Min(count, 8);
        }
    }

    private static string FormatCompactCpuName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "未知处理器";
        var cleaned = System.Text.RegularExpressions.Regex.Replace(rawName, @"^\d+(st|nd|rd|th)\s+Gen\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        cleaned = cleaned.Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
                         .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
                         .Replace("Processor", "", StringComparison.OrdinalIgnoreCase);
        int atIdx = cleaned.IndexOf(" @", StringComparison.Ordinal);
        if (atIdx > 0) cleaned = cleaned[..atIdx];
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
        return string.IsNullOrEmpty(cleaned) ? rawName.Trim() : cleaned;
    }

    [ObservableProperty]
    private string _coreSummary = "";

    [ObservableProperty]
    private string _targetProcessName = "";

    [ObservableProperty]
    private ImageSource? _targetProcessIcon;

    public bool HasTargetProcessIcon => TargetProcessIcon != null;

    partial void OnTargetProcessIconChanged(ImageSource? value) => OnPropertyChanged(nameof(HasTargetProcessIcon));

    [ObservableProperty]
    private string _processStatus = "等待中";

    [ObservableProperty]
    private AppStatus _appStatus = AppStatus.Standby;

    [ObservableProperty]
    private string _statusText = "STANDBY";

    [ObservableProperty]
    private Models.BindingMode _selectedBindingMode = Models.BindingMode.Dynamic;

    [ObservableProperty]
    private CpuCore? _priorityCore;

    [ObservableProperty]
    private string _logMessage = "";

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isProcessFound;

    [ObservableProperty]
    private CpuVendor _cpuVendor = CpuVendor.Unknown;

    [ObservableProperty]
    private bool _isAmd;

    [ObservableProperty]
    private bool _isIntel;

    [ObservableProperty]
    private bool _isX3D;

    [ObservableProperty]
    private bool _isHybrid;

    [ObservableProperty]
    private bool _hasMutipleCcds;

    [ObservableProperty]
    private PresetType _selectedPreset = PresetType.Custom;

    [ObservableProperty]
    private int _selectedCoreCount;

    [ObservableProperty]
    private bool _autoStartMonitoring;

    [ObservableProperty]
    private bool _autoApplyOnProcessStart;
    
    [ObservableProperty]
    private ProcessPriorityLevel _selectedPriority = ProcessPriorityLevel.Normal;
    
    [ObservableProperty]
    private bool _applyToChildThreads = true;
    
    [ObservableProperty]
    private string _runTimeText = "00:00:00";
    
    [ObservableProperty]
    private int _applyCount;
    
    [ObservableProperty]
    private ProfileConfig? _selectedProfile;

    // ===== 多进程管理属性 =====
    [ObservableProperty]
    private ProcessGroup? _selectedProcessGroup;

    [ObservableProperty]
    private string _newProcessName = string.Empty;

    [ObservableProperty]
    private int _totalMonitoredProcesses;

    // ===== 游戏优化属性 =====
    [ObservableProperty]
    private GameInfo? _selectedGame;

    [ObservableProperty]
    private bool _isGameMonitorEnabled = true;

    [ObservableProperty]
    private bool _isScanningGames;

    [ObservableProperty]
    private int _runningGamesCount;

    // ===== 简洁导航与引导状态 =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQuickTabActive))]
    [NotifyPropertyChangedFor(nameof(IsGamesTabActive))]
    [NotifyPropertyChangedFor(nameof(IsProfilesTabActive))]
    private int _selectedTabIndex;

    [ObservableProperty]
    private bool _isAdvancedExpanded;

    [ObservableProperty]
    private string _friendlyCpuSummary = "";

    public bool IsQuickTabActive => SelectedTabIndex == 0;
    public bool IsGamesTabActive => SelectedTabIndex == 1;
    public bool IsProfilesTabActive => SelectedTabIndex == 2;

    partial void OnSelectedTabIndexChanged(int value)
    {
        // 仅在切换到游戏库页时按需异步补全缺失图标，保持冷启动低内存
        if (value == 1 && Games.Count > 0)
        {
            _ = _gameService.PopulateMissingIconsAsync(Games);
        }
    }

    public bool IsGamingPresetActive => SelectedPreset == PresetType.Gaming;
    public bool IsPowerSavePresetActive => SelectedPreset == PresetType.PowerSave;
    public bool IsProductivityPresetActive => SelectedPreset == PresetType.Productivity;
    public bool IsCustomPresetActive => SelectedPreset is PresetType.Custom or PresetType.SingleCcd;

    public bool HasTargetProcess => !string.IsNullOrWhiteSpace(TargetProcessName);
    public bool HasGames => Games.Count > 0;
    public bool ShowEmptyGamesState => !IsScanningGames && Games.Count == 0;
    public bool HasProfiles => Profiles.Count > 0;
    public bool HasProcessGroups => ProcessGroups.Count > 0;

    public string PrimaryActionText => IsRunning ? "停止优化" : "开始优化";

    public string HeroStatusTitle
    {
        get
        {
            if (IsRunning)
            {
                return IsProcessFound
                    ? $"正在加速 {TargetProcessName}"
                    : $"等待 {TargetProcessName} 启动";
            }
            return HasTargetProcess
                ? $"已就绪 · {TargetProcessName}"
                : "选择程序，一键开启优化";
        }
    }

    public string HeroStatusSubtitle
    {
        get
        {
            if (IsRunning)
            {
                return $"已分配 {SelectedCoreCount} 核 · {GetFriendlyBindingModeName(SelectedBindingMode)} · {GetPriorityName(SelectedPriority)}优先级";
            }
            if (!HasTargetProcess)
            {
                return "无需了解专业参数，选好游戏或软件后再挑一个场景方案即可";
            }
            return $"当前方案：{GetPresetDisplayName(SelectedPreset)} · {SelectedCoreCount} 核 · {GetFriendlyBindingModeName(SelectedBindingMode)}";
        }
    }

    // ===== Clash 风格顺序分流规则引擎属性 =====
    [ObservableProperty]
    private bool _isRuleEngineEnabled;

    [ObservableProperty]
    private int _ruleEngineManagedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisualRulesMode))]
    [NotifyPropertyChangedFor(nameof(IsProfilesSubTabActive))]
    private int _ruleSubViewIndex; // 0 = 规则列表, 1 = YAML 源码, 2 = 档案备份

    [ObservableProperty]
    private string _rulesYamlText = string.Empty;

    [ObservableProperty]
    private string? _yamlValidationError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewRulePatternRequired))]
    private RuleMatchType _newRuleMatchType = RuleMatchType.ProcessName;

    [ObservableProperty]
    private string _newRulePattern = string.Empty;

    [ObservableProperty]
    private RulePolicyType _newRulePolicy = RulePolicyType.GameBoost;

    [ObservableProperty]
    private string _newRuleNote = string.Empty;

    [ObservableProperty]
    private double _overallCpuLoad;

    public bool IsVisualRulesMode => RuleSubViewIndex == 0;
    public bool IsYamlEditMode => RuleSubViewIndex == 1;
    public bool IsProfilesSubTabActive => RuleSubViewIndex == 2;
    public bool IsNewRulePatternRequired => NewRuleMatchType != RuleMatchType.MatchAll;
    public string OverallCpuLoadText => $"{OverallCpuLoad:F0}%";

    partial void OnRuleSubViewIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsVisualRulesMode));
        OnPropertyChanged(nameof(IsYamlEditMode));
        OnPropertyChanged(nameof(IsProfilesSubTabActive));
        if (value == 1)
        {
            RulesYamlText = RoutingRule.SerializeToYaml(Rules);
            YamlValidationError = null;
        }
    }

    partial void OnOverallCpuLoadChanged(double value) => OnPropertyChanged(nameof(OverallCpuLoadText));

    public ObservableCollection<RoutingRule> Rules { get; } = new();
    public static IEnumerable<RuleMatchType> RuleMatchTypes => Enum.GetValues<RuleMatchType>();
    public static IEnumerable<RulePolicyType> RulePolicies => Enum.GetValues<RulePolicyType>();

    // ===== NUMA 优化属性 =====
    [ObservableProperty]
    private bool _isNumaSupported;

    [ObservableProperty]
    private string _numaTopology = "";

    [ObservableProperty]
    private NumaNodeInfo? _selectedNumaNode;

    [ObservableProperty]
    private bool _enableNumaOptimization = true;

    [ObservableProperty]
    private string? _crossNumaWarning;

    public ObservableCollection<CpuCore> Cores { get; } = new();
    public ObservableCollection<ProcessGroup> ProcessGroups { get; } = new();
    public ObservableCollection<MonitoredProcess> MonitoredProcesses { get; } = new();
    public ObservableCollection<CpuCore> AvailablePriorityCores { get; } = new();
    public ObservableCollection<PresetConfig> Presets { get; } = new();
    public ObservableCollection<ProfileConfig> Profiles { get; } = new();
    public ObservableCollection<GameInfo> Games { get; } = new();
    public ObservableCollection<NumaNodeInfo> NumaNodes { get; } = new();
    
    public static IEnumerable<ProcessPriorityLevel> PriorityLevels => Enum.GetValues<ProcessPriorityLevel>();

    public bool DontAskOnClose => _config.DontAskOnClose;
    public bool MinimizeToTray => _config.MinimizeToTray;

    public void SaveCloseBehavior(bool dontAskAgain, bool minimizeToTray)
    {
        _config.DontAskOnClose = dontAskAgain;
        _config.MinimizeToTray = minimizeToTray;
        _config.Save();
    }

    public MainViewModel()
    {
        _cpuService = new CpuService();
        _processService = new ProcessService();
        _affinityService = new AffinityService(_processService);
        _gameService = new GameService(_processService);
        _numaService = new NumaService();
        _ruleEngineService = new RuleEngineService(_affinityService, _cpuService);
        _config = AppConfig.Load();

        _autoScanTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _autoScanTimer.Tick += AutoScanTimer_Tick;
        
        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += StatsTimer_Tick;

        _miniTelemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _miniTelemetryTimer.Tick += MiniTelemetryTimer_Tick;

        Games.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasGames));
            OnPropertyChanged(nameof(ShowEmptyGamesState));
        };
        Profiles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasProfiles));
        ProcessGroups.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasProcessGroups));

        InitializeCpuInfo();
        InitializePresets();
        InitializeNuma();
        InitializeGameService();
        InitializeRuleEngine();
        LoadConfig();
        LoadProfiles();
        LoadProcessGroups();
        LoadGames();
        UpdateSelectedCoreCount();
        NotifyHeroStatusChanged();

        // 采样一次基线并启动侧边栏轻量核心微矩阵
        _affinityService.SamplePerCoreUsage();
        _miniTelemetryTimer.Start();

        if (!string.IsNullOrEmpty(TargetProcessName))
        {
            RefreshTargetProcessIconAsync(TargetProcessName);
        }

        _isInitializing = false;

        if (_config.AutoApplyOnStart && !string.IsNullOrEmpty(TargetProcessName))
        {
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                ApplyConfig();
            }), DispatcherPriority.Loaded);
        }
    }
    
    private void StatsTimer_Tick(object? sender, EventArgs e)
    {
        if (IsRunning)
        {
            var stats = _affinityService.Statistics;
            var elapsed = DateTime.Now - stats.StartTime;
            RunTimeText = elapsed.ToString(@"hh\:mm\:ss");
            ApplyCount = stats.ApplyCount;
        }
    }

    private void AutoScanTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsRunning && AutoApplyOnProcessStart && !string.IsNullOrWhiteSpace(TargetProcessName))
        {
            var processes = _processService.FindProcessesByName(TargetProcessName);
            if (processes.Count > 0)
            {
                LogMessage = $"检测到 {TargetProcessName}，自动应用";
                ApplyConfig();
            }
        }
    }

    partial void OnAutoStartMonitoringChanged(bool value)
    {
        if (!_isInitializing)
        {
            _config.AutoApplyOnStart = value;
            _config.Save();
        }
    }

    partial void OnAutoApplyOnProcessStartChanged(bool value)
    {
        if (value)
        {
            _autoScanTimer.Start();
            if (!_isInitializing)
            {
                LogMessage = "已启用进程自动监控";
            }
        }
        else
        {
            _autoScanTimer.Stop();
            if (!_isInitializing)
            {
                LogMessage = "已禁用进程自动监控";
            }
        }

        if (!_isInitializing)
        {
            _config.AutoApplyOnProcessStart = value;
            _config.Save();
        }
    }

    private void InitializeCpuInfo()
    {
        try
        {
            // 先取消之前的订阅
            UnsubscribeCoreEvents();
            
            CpuInfo = _cpuService.GetCpuInfo();
            CpuName = CpuInfo.Name;
            CoreSummary = _cpuService.GetCoreSummary(CpuInfo);
            FriendlyCpuSummary = BuildFriendlyCpuSummary(CpuInfo);
            CpuVendor = CpuInfo.Vendor;
            IsAmd = CpuInfo.Vendor == CpuVendor.AMD;
            IsIntel = CpuInfo.Vendor == CpuVendor.Intel;
            IsX3D = CpuInfo.IsX3D;
            IsHybrid = CpuInfo.IsHybridArchitecture;
            HasMutipleCcds = CpuInfo.CcdCount > 1;

            Cores.Clear();
            AvailablePriorityCores.Clear();

            foreach (var core in CpuInfo.Cores)
            {
                // 使用命名方法而非 lambda，便于取消订阅
                core.PropertyChanged += Core_PropertyChanged;
                _subscribedCores.Add(new WeakReference<CpuCore>(core));
                
                Cores.Add(core);
                AvailablePriorityCores.Add(core);
            }

            OnPropertyChanged(nameof(MiniMatrixColumns));

            if (AvailablePriorityCores.Count > 0)
            {
                PriorityCore = AvailablePriorityCores[0];
            }
        }
        catch (Exception ex)
        {
            CpuName = "CPU 检测失败";
            LogMessage = $"错误: {ex.Message}";
        }
    }

    /// <summary>
    /// 核心属性变化处理（避免使用 lambda 导致内存泄漏）
    /// </summary>
    private void Core_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isBatchUpdatingCores && e.PropertyName == nameof(CpuCore.IsSelected))
        {
            UpdateSelectedCoreCount();
        }
    }

    /// <summary>
    /// 批量更新核心选中状态，避免逐个触发计数与跨 NUMA 警告重算
    /// </summary>
    private void BatchUpdateCores(Action updateAction)
    {
        _isBatchUpdatingCores = true;
        try
        {
            updateAction();
        }
        finally
        {
            _isBatchUpdatingCores = false;
        }
        UpdateSelectedCoreCount();
    }

    /// <summary>
    /// 取消所有核心事件订阅
    /// </summary>
    private void UnsubscribeCoreEvents()
    {
        foreach (var weakRef in _subscribedCores)
        {
            if (weakRef.TryGetTarget(out var core))
            {
                core.PropertyChanged -= Core_PropertyChanged;
            }
        }
        _subscribedCores.Clear();
    }

    private void UpdateSelectedCoreCount()
    {
        SelectedCoreCount = Cores.Count(c => c.IsSelected);
    }

    private void InitializePresets()
    {
        Presets.Clear();
        
        Presets.Add(new PresetConfig 
        { 
            Name = "游戏模式",
            Icon = "\uE7FC",
            Description = "优先使用高性能核心",
            Type = PresetType.Gaming 
        });
        
        Presets.Add(new PresetConfig 
        { 
            Name = "省电模式",
            Icon = "\uEBB5",
            Description = "优先使用低功耗核心",
            Type = PresetType.PowerSave 
        });
        
        Presets.Add(new PresetConfig 
        { 
            Name = "生产力模式",
            Icon = "\uE8A5",
            Description = "使用全部核心",
            Type = PresetType.Productivity 
        });
        
        if (IsAmd && HasMutipleCcds)
        {
            Presets.Add(new PresetConfig 
            { 
                Name = "单CCD模式",
                Icon = "\uE950",
                Description = "仅使用CCD0（低延迟）",
                Type = PresetType.SingleCcd 
            });
        }
    }

    private void LoadConfig()
    {
        if (!string.IsNullOrEmpty(_config.TargetProcessName))
        {
            TargetProcessName = _config.TargetProcessName;
        }

        if (_config.SelectedCoreIndices.Count > 0)
        {
            BatchUpdateCores(() =>
            {
                foreach (var core in Cores)
                {
                    core.IsSelected = _config.SelectedCoreIndices.Contains(core.Index);
                }
            });
        }

        if (_config.PriorityCoreIndex.HasValue)
        {
            PriorityCore = Cores.FirstOrDefault(c => c.Index == _config.PriorityCoreIndex.Value);
        }

        SelectedBindingMode = _config.BindingMode;
        AutoStartMonitoring = _config.AutoApplyOnStart;
        AutoApplyOnProcessStart = _config.AutoApplyOnProcessStart;
        IsRuleEngineEnabled = _config.EnableRuleEngine;
        SelectedPriority = _config.ProcessPriority;
        ApplyToChildThreads = _config.ApplyToChildThreads;
    }
    
    private void LoadProfiles()
    {
        Profiles.Clear();
        foreach (var profile in _config.Profiles)
        {
            Profiles.Add(profile);
        }
    }

    /// <summary>
    /// 加载进程组配置
    /// </summary>
    private void LoadProcessGroups()
    {
        ProcessGroups.Clear();
        foreach (var groupConfig in _config.ProcessGroups)
        {
            var group = new ProcessGroup
            {
                Id = groupConfig.Id,
                Name = groupConfig.Name,
                ProcessNames = new ObservableCollection<string>(groupConfig.ProcessNames),
                SelectedCoreIndices = new List<int>(groupConfig.SelectedCoreIndices),
                PriorityCoreIndex = groupConfig.PriorityCoreIndex,
                BindingMode = groupConfig.BindingMode,
                ProcessPriority = groupConfig.ProcessPriority,
                IsEnabled = groupConfig.IsEnabled,
                CreatedAt = groupConfig.CreatedAt
            };
            ProcessGroups.Add(group);
        }
    }

    /// <summary>
    /// 保存进程组配置
    /// </summary>
    private void SaveProcessGroups()
    {
        _config.ProcessGroups.Clear();
        foreach (var group in ProcessGroups)
        {
            _config.ProcessGroups.Add(new ProcessGroupConfig
            {
                Id = group.Id,
                Name = group.Name,
                ProcessNames = group.ProcessNames.ToList(),
                SelectedCoreIndices = group.SelectedCoreIndices.ToList(),
                PriorityCoreIndex = group.PriorityCoreIndex,
                BindingMode = group.BindingMode,
                ProcessPriority = group.ProcessPriority,
                IsEnabled = group.IsEnabled,
                CreatedAt = group.CreatedAt
            });
        }
        _config.Save();
    }

    private void SaveConfig()
    {
        _config.TargetProcessName = TargetProcessName;
        _config.SelectedCoreIndices = Cores.Where(c => c.IsSelected).Select(c => c.Index).ToList();
        _config.PriorityCoreIndex = PriorityCore?.Index;
        _config.BindingMode = SelectedBindingMode;
        _config.AutoApplyOnStart = AutoStartMonitoring;
        _config.AutoApplyOnProcessStart = AutoApplyOnProcessStart;
        _config.EnableRuleEngine = IsRuleEngineEnabled;
        _config.ProcessPriority = SelectedPriority;
        _config.ApplyToChildThreads = ApplyToChildThreads;
        _config.Save();
    }

    private void NotifyHeroStatusChanged()
    {
        OnPropertyChanged(nameof(HasTargetProcess));
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(HeroStatusTitle));
        OnPropertyChanged(nameof(HeroStatusSubtitle));
        OnPropertyChanged(nameof(IsGamingPresetActive));
        OnPropertyChanged(nameof(IsPowerSavePresetActive));
        OnPropertyChanged(nameof(IsProductivityPresetActive));
        OnPropertyChanged(nameof(IsCustomPresetActive));
        OnPropertyChanged(nameof(ShowEmptyGamesState));
    }

    partial void OnTargetProcessNameChanged(string value) => NotifyHeroStatusChanged();
    partial void OnIsRunningChanged(bool value) => NotifyHeroStatusChanged();
    partial void OnIsProcessFoundChanged(bool value) => NotifyHeroStatusChanged();
    partial void OnSelectedBindingModeChanged(Models.BindingMode value) => NotifyHeroStatusChanged();
    partial void OnSelectedPriorityChanged(ProcessPriorityLevel value) => NotifyHeroStatusChanged();
    partial void OnSelectedPresetChanged(PresetType value) => NotifyHeroStatusChanged();
    partial void OnIsScanningGamesChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyGamesState));

    private static string BuildFriendlyCpuSummary(CpuInfo cpuInfo)
    {
        if (cpuInfo.Vendor == CpuVendor.Intel && cpuInfo.IsHybridArchitecture)
        {
            return $"{cpuInfo.PCoreCount} 性能大核 + {cpuInfo.ECoreCount} 省电小核 · {cpuInfo.LogicalProcessorCount} 线程";
        }
        if (cpuInfo.Vendor == CpuVendor.AMD && cpuInfo.IsX3D)
        {
            int normalCores = Math.Max(0, cpuInfo.PhysicalCoreCount - cpuInfo.VCacheCoreCount);
            return normalCores > 0
                ? $"{cpuInfo.VCacheCoreCount} 核 3D 缓存 + {normalCores} 核标准 · {cpuInfo.LogicalProcessorCount} 线程"
                : $"{cpuInfo.VCacheCoreCount} 核 3D 缓存 · {cpuInfo.LogicalProcessorCount} 线程";
        }
        if (cpuInfo.Vendor == CpuVendor.AMD && cpuInfo.CcdCount > 1)
        {
            return $"{cpuInfo.CcdCount} 组 CCD · {cpuInfo.PhysicalCoreCount} 核 {cpuInfo.LogicalProcessorCount} 线程";
        }
        return $"{cpuInfo.PhysicalCoreCount} 物理核心 · {cpuInfo.LogicalProcessorCount} 线程";
    }

    private static string GetPresetDisplayName(PresetType preset) => preset switch
    {
        PresetType.Gaming => "游戏加速",
        PresetType.PowerSave => "省电静音",
        PresetType.Productivity => "满血性能",
        PresetType.SingleCcd => "单 CCD 低延迟",
        _ => "自定义核心"
    };

    private static string GetFriendlyBindingModeName(Models.BindingMode mode) => mode switch
    {
        Models.BindingMode.Dynamic => "智能弹性",
        Models.BindingMode.Static => "固定锁定",
        Models.BindingMode.D2 => "首选核心",
        Models.BindingMode.D3PowerSave => "节能模式",
        Models.BindingMode.RoundRobin => "线程轮询",
        Models.BindingMode.LoadBalance => "实时均衡",
        _ => "智能弹性"
    };

    [RelayCommand]
    private void SelectTab(object? tabParam)
    {
        if (tabParam is int idx)
        {
            SelectedTabIndex = idx;
        }
        else if (tabParam is string s && int.TryParse(s, out int parsed))
        {
            SelectedTabIndex = parsed;
        }
    }

    [RelayCommand]
    private void ToggleAdvanced()
    {
        IsAdvancedExpanded = !IsAdvancedExpanded;
    }

    [RelayCommand]
    private void TogglePrimaryAction()
    {
        if (IsRunning)
        {
            Stop();
            return;
        }

        if (string.IsNullOrWhiteSpace(TargetProcessName))
        {
            BrowseProcess();
            if (!string.IsNullOrWhiteSpace(TargetProcessName))
            {
                ApplyConfig();
            }
            return;
        }

        ApplyConfig();
    }

    [RelayCommand]
    private void ApplyPreset(PresetType presetType)
    {
        switch (presetType)
        {
            case PresetType.Gaming:
                ApplyGamingPreset();
                SelectedPreset = PresetType.Gaming;
                break;
            case PresetType.PowerSave:
                ApplyPowerSavePreset();
                SelectedPreset = PresetType.PowerSave;
                break;
            case PresetType.Productivity:
                SelectedPriority = ProcessPriorityLevel.Normal;
                SelectedBindingMode = Models.BindingMode.Dynamic;
                BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = true; });
                SelectedPreset = PresetType.Productivity;
                LogMessage = "满血性能：开放全部核心，适合渲染、剪辑与编译";
                break;
            case PresetType.SingleCcd:
                SelectedPriority = ProcessPriorityLevel.High;
                SelectedBindingMode = Models.BindingMode.Dynamic;
                BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = core.CcdId == 0; });
                SelectedPreset = PresetType.SingleCcd;
                LogMessage = "单 CCD 模式：仅用 CCD0 降低跨核延迟";
                break;
            case PresetType.Custom:
                SelectedPreset = PresetType.Custom;
                IsAdvancedExpanded = true;
                LogMessage = "已切换到自定义模式，可在下方自由勾选核心";
                break;
        }

        UpdateSelectedCoreCount();

        if (IsRunning && presetType != PresetType.Custom && !string.IsNullOrWhiteSpace(TargetProcessName))
        {
            ApplyConfig();
        }
    }

    private void ApplyGamingPreset()
    {
        SelectedPriority = ProcessPriorityLevel.High;
        
        if (IsIntel && IsHybrid)
        {
            BatchUpdateCores(() =>
            {
                foreach (var core in Cores) core.IsSelected = core.CoreType == CoreType.PCore;
            });
            LogMessage = "游戏模式：P核 + 高优先级";
        }
        else if (IsAmd && IsX3D)
        {
            BatchUpdateCores(() =>
            {
                foreach (var core in Cores) core.IsSelected = core.CoreType == CoreType.VCache;
            });
            LogMessage = "游戏模式：3D V-Cache 核心 + 高优先级";
        }
        else if (IsAmd && HasMutipleCcds)
        {
            BatchUpdateCores(() =>
            {
                foreach (var core in Cores) core.IsSelected = core.CcdId == 0;
            });
            LogMessage = "游戏模式：CCD0 + 高优先级";
        }
        else
        {
            SelectAll();
            LogMessage = "游戏模式：全核心 + 高优先级";
        }

        SelectedBindingMode = Models.BindingMode.Dynamic;
    }

    private void ApplyPowerSavePreset()
    {
        SelectedPriority = ProcessPriorityLevel.BelowNormal;
        
        if (IsIntel && IsHybrid)
        {
            BatchUpdateCores(() =>
            {
                foreach (var core in Cores) core.IsSelected = core.CoreType == CoreType.ECore;
            });
            LogMessage = "省电模式：E核 + 低优先级";
        }
        else if (IsAmd && HasMutipleCcds)
        {
            BatchUpdateCores(() =>
            {
                foreach (var core in Cores) core.IsSelected = core.CcdId == 0 && !core.IsHyperThread;
            });
            LogMessage = "省电模式：CCD0 主线程 + 低优先级";
        }
        else
        {
            BatchUpdateCores(() =>
            {
                int count = 0;
                int halfCount = Cores.Count / 2;
                foreach (var core in Cores)
                {
                    core.IsSelected = count++ < halfCount;
                }
            });
            LogMessage = "省电模式：半数核心 + 低优先级";
        }

        SelectedBindingMode = Models.BindingMode.D3PowerSave;
    }

    [RelayCommand]
    private void SelectAllPCores()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = core.CoreType == CoreType.PCore; });
        LogMessage = "已选择所有 P 核";
        SelectedPreset = PresetType.Custom;
    }

    [RelayCommand]
    private void SelectAllECores()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = core.CoreType == CoreType.ECore; });
        LogMessage = "已选择所有 E 核";
        SelectedPreset = PresetType.Custom;
    }

    [RelayCommand]
    private void SelectVCacheCores()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = core.CoreType == CoreType.VCache; });
        LogMessage = "已选择所有 3D V-Cache 核心";
        SelectedPreset = PresetType.Custom;
    }

    [RelayCommand]
    private void SelectStandardCores()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = core.CoreType == CoreType.Standard; });
        LogMessage = "已选择所有标准核心";
        SelectedPreset = PresetType.Custom;
    }

    [RelayCommand]
    private void SelectCcd0()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = core.CcdId == 0; });
        LogMessage = "已选择 CCD0";
        SelectedPreset = PresetType.Custom;
    }

    [RelayCommand]
    private void SelectCcd1()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = core.CcdId == 1; });
        LogMessage = "已选择 CCD1";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 仅选择主线程（排除HT/SMT）
    /// </summary>
    [RelayCommand]
    private void SelectPrimaryThreadsOnly()
    {
        if (CpuInfo == null) return;
        
        var primaryCores = _cpuService.GetPrimaryThreadCores(CpuInfo).ToHashSet();
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = primaryCores.Contains(core.Index); });
        LogMessage = $"已选择 {primaryCores.Count} 个主线程";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 隔核选择（奇数核心）
    /// </summary>
    [RelayCommand]
    private void SelectAlternatingOdd()
    {
        if (CpuInfo == null) return;
        
        var alternateCores = _cpuService.GetAlternatingCores(CpuInfo, startWithFirst: true).ToHashSet();
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = alternateCores.Contains(core.Index); });
        LogMessage = $"已隔核选择 {alternateCores.Count} 个核心（奇数）";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 隔核选择（偶数核心）
    /// </summary>
    [RelayCommand]
    private void SelectAlternatingEven()
    {
        if (CpuInfo == null) return;
        
        var alternateCores = _cpuService.GetAlternatingCores(CpuInfo, startWithFirst: false).ToHashSet();
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = alternateCores.Contains(core.Index); });
        LogMessage = $"已隔核选择 {alternateCores.Count} 个核心（偶数）";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 选择高性能核心（P核/V-Cache）
    /// </summary>
    [RelayCommand]
    private void SelectHighPerformanceCores()
    {
        if (CpuInfo == null) return;
        
        var highPerfCores = _cpuService.GetHighPerformanceCores(CpuInfo).ToHashSet();
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = highPerfCores.Contains(core.Index); });
        
        var typeLabel = IsIntel && IsHybrid ? "P核" : (IsX3D ? "V-Cache核心" : "全部核心");
        LogMessage = $"已选择 {highPerfCores.Count} 个{typeLabel}";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 选择低功耗核心（E核/标准核心）
    /// </summary>
    [RelayCommand]
    private void SelectEfficiencyCores()
    {
        if (CpuInfo == null) return;
        
        var effCores = _cpuService.GetEfficiencyCores(CpuInfo).ToHashSet();
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = effCores.Contains(core.Index); });
        
        var typeLabel = IsIntel && IsHybrid ? "E核" : (IsX3D ? "标准核心" : "");
        LogMessage = effCores.Count > 0 
            ? $"已选择 {effCores.Count} 个{typeLabel}" 
            : "当前CPU无低功耗核心";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 按物理核心选择（选中指定物理核心的所有线程）
    /// </summary>
    [RelayCommand]
    private void SelectByPhysicalCore(int physicalCoreId)
    {
        BatchUpdateCores(() =>
        {
            foreach (var core in Cores)
            {
                if (core.PhysicalCoreId == physicalCoreId)
                {
                    core.IsSelected = !core.IsSelected;
                }
            }
        });
        LogMessage = $"切换物理核心 {physicalCoreId}";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 选择指定CCX的核心
    /// </summary>
    [RelayCommand]
    private void SelectCcx(string ccxParam)
    {
        if (CpuInfo == null || string.IsNullOrEmpty(ccxParam)) return;
        
        var parts = ccxParam.Split(',');
        if (parts.Length != 2) return;
        
        if (int.TryParse(parts[0], out int ccdId) && int.TryParse(parts[1], out int ccxId))
        {
            var ccxCores = _cpuService.GetCcxCores(CpuInfo, ccdId, ccxId).ToHashSet();
            BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = ccxCores.Contains(core.Index); });
            LogMessage = $"已选择 CCD{ccdId} CCX{ccxId} 的 {ccxCores.Count} 个核心";
            SelectedPreset = PresetType.Custom;
        }
    }

    /// <summary>
    /// 反选核心
    /// </summary>
    [RelayCommand]
    private void InvertSelection()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = !core.IsSelected; });
        LogMessage = "已反选";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 选择前N个核心
    /// </summary>
    [RelayCommand]
    private void SelectFirstNCores(int count)
    {
        BatchUpdateCores(() =>
        {
            int selected = 0;
            foreach (var core in Cores.OrderBy(c => c.Index))
            {
                core.IsSelected = selected < count;
                selected++;
            }
        });
        LogMessage = $"已选择前 {count} 个核心";
        SelectedPreset = PresetType.Custom;
    }

    /// <summary>
    /// 选择后N个核心
    /// </summary>
    [RelayCommand]
    private void SelectLastNCores(int count)
    {
        BatchUpdateCores(() =>
        {
            int startIndex = Math.Max(0, Cores.Count - count);
            int index = 0;
            foreach (var core in Cores.OrderBy(c => c.Index))
            {
                core.IsSelected = index >= startIndex;
                index++;
            }
        });
        LogMessage = $"已选择后 {count} 个核心";
        SelectedPreset = PresetType.Custom;
    }

    [RelayCommand]
    private void SelectAll()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = true; });
        LogMessage = "已全选";
        SelectedPreset = PresetType.Custom;
    }

    [RelayCommand]
    private void ClearSelection()
    {
        BatchUpdateCores(() => { foreach (var core in Cores) core.IsSelected = false; });
        LogMessage = "已清空";
        SelectedPreset = PresetType.Custom;
    }

    [RelayCommand]
    private void ApplySelection()
    {
        var selectedCores = Cores.Where(c => c.IsSelected).ToList();
        if (selectedCores.Count == 0)
        {
            LogMessage = "请至少选择一个核心";
            return;
        }

        var mask = _affinityService.CalculateAffinityMask(selectedCores);
        if (IsRunning && !string.IsNullOrWhiteSpace(TargetProcessName))
        {
            // 运行中点击“应用”时直接热更新监控掩码
            ApplyConfig();
            LogMessage = $"已热更新掩码: 0x{mask:X}，{selectedCores.Count} 核心";
            return;
        }

        LogMessage = $"掩码: 0x{mask:X}，{selectedCores.Count} 核心";
        SaveConfig();
    }

    private void RefreshTargetProcessIconAsync(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            TargetProcessIcon = null;
            return;
        }

        Task.Run(() => _processService.TryGetProcessIconByName(processName))
            .ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (string.Equals(TargetProcessName, processName, StringComparison.OrdinalIgnoreCase))
                        {
                            TargetProcessIcon = t.Result;
                        }
                    });
                }
            });
    }

    [RelayCommand]
    private void ScanProcess()
    {
        if (string.IsNullOrWhiteSpace(TargetProcessName))
        {
            ProcessStatus = "未选择程序";
            TargetProcessIcon = null;
            return;
        }

        var processes = _processService.FindProcessesByName(TargetProcessName);
        
        if (processes.Count > 0)
        {
            ProcessStatus = $"运行中 ({processes.Count})";
            IsProcessFound = true;
            RefreshTargetProcessIconAsync(TargetProcessName);
        }
        else
        {
            ProcessStatus = "等待启动";
            IsProcessFound = false;
        }
    }

    [RelayCommand]
    private void BrowseProcess()
    {
        var selector = new ProcessSelectorWindow
        {
            Owner = Application.Current.MainWindow
        };

        if (selector.ShowDialog() == true && !string.IsNullOrEmpty(selector.SelectedProcessName))
        {
            TargetProcessName = selector.SelectedProcessName;
            if (selector.SelectedProcessIcon != null)
            {
                TargetProcessIcon = selector.SelectedProcessIcon;
            }
            ScanProcess();
            SaveConfig();
        }
    }

    [RelayCommand]
    private void ApplyConfig()
    {
        if (string.IsNullOrWhiteSpace(TargetProcessName))
        {
            LogMessage = "请输入目标进程名";
            return;
        }

        var selectedCores = Cores.Where(c => c.IsSelected).ToList();
        if (selectedCores.Count == 0)
        {
            LogMessage = "请至少选择一个核心";
            return;
        }

        var selectedCoreIndices = selectedCores.Select(c => c.Index).ToList();
        var efficiencyCoreIndices = CpuInfo != null ? _cpuService.GetEfficiencyCores(CpuInfo) : null;
        int? priorityCoreIndex = PriorityCore?.Index;

        _affinityService.StartMonitoring(
            TargetProcessName,
            selectedCoreIndices,
            SelectedBindingMode,
            priorityCoreIndex,
            SelectedPriority,
            ApplyToChildThreads,
            _config.MonitorInterval,
            efficiencyCoreIndices,
            status => Application.Current?.Dispatcher.BeginInvoke(() => LogMessage = status),
            found => Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsProcessFound = found;
                ProcessStatus = found ? "运行中" : "等待中";
            })
        );

        IsRunning = true;
        AppStatus = AppStatus.Running;
        StatusText = "RUNNING";
        _statsTimer.Start();
        LogMessage = $"监控 {TargetProcessName}，{selectedCores.Count} 核心，{GetBindingModeName(SelectedBindingMode)}，{GetPriorityName(SelectedPriority)}";
        
        SaveConfig();
    }

    [RelayCommand]
    private void Stop()
    {
        _affinityService.StopMonitoring();
        _statsTimer.Stop();
        
        IsRunning = false;
        AppStatus = AppStatus.Standby;
        StatusText = "STANDBY";
        ProcessStatus = "已停止";
        LogMessage = $"已停止，运行 {RunTimeText}，应用 {ApplyCount} 次";
    }

    [RelayCommand]
    private void ToggleAutoStart()
    {
        AutoStartMonitoring = !AutoStartMonitoring;
        _config.AutoApplyOnStart = AutoStartMonitoring;
        _config.Save();
        LogMessage = AutoStartMonitoring ? "已启用自启" : "已禁用自启";
    }
    
    [RelayCommand]
    private void SaveProfile()
    {
        if (string.IsNullOrWhiteSpace(TargetProcessName))
        {
            LogMessage = "请先设置进程名";
            return;
        }
        
        var profile = new ProfileConfig
        {
            Name = $"{TargetProcessName} 配置",
            ProcessName = TargetProcessName,
            SelectedCoreIndices = Cores.Where(c => c.IsSelected).Select(c => c.Index).ToList(),
            PriorityCoreIndex = PriorityCore?.Index,
            BindingMode = SelectedBindingMode,
            ProcessPriority = SelectedPriority,
            CreatedAt = DateTime.Now
        };
        
        Profiles.Add(profile);
        _config.Profiles.Add(profile);
        _config.Save();
        
        LogMessage = $"已保存配置: {profile.Name}";
    }
    
    [RelayCommand]
    private void LoadProfile(ProfileConfig? profile)
    {
        if (profile == null) return;
        
        TargetProcessName = profile.ProcessName;
        
        BatchUpdateCores(() =>
        {
            foreach (var core in Cores)
            {
                core.IsSelected = profile.SelectedCoreIndices.Contains(core.Index);
            }
        });
        
        if (profile.PriorityCoreIndex.HasValue)
        {
            PriorityCore = Cores.FirstOrDefault(c => c.Index == profile.PriorityCoreIndex.Value);
        }
        
        SelectedBindingMode = profile.BindingMode;
        SelectedPriority = profile.ProcessPriority;
        
        LogMessage = $"已加载: {profile.Name}";
    }
    
    [RelayCommand]
    private void DeleteProfile(ProfileConfig? profile)
    {
        if (profile == null) return;
        
        Profiles.Remove(profile);
        _config.Profiles.Remove(profile);
        _config.Save();
        
        LogMessage = $"已删除: {profile.Name}";
    }
    
    [RelayCommand]
    private void ExportConfig()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "JSON 文件|*.json",
            FileName = "thread_optimization_config.json"
        };
        
        if (dialog.ShowDialog() == true)
        {
            try
            {
                var json = _config.Export();
                System.IO.File.WriteAllText(dialog.FileName, json);
                LogMessage = "配置已导出";
            }
            catch (Exception ex)
            {
                LogMessage = $"导出失败: {ex.Message}";
            }
        }
    }
    
    // ===== 多进程管理命令 =====

    [RelayCommand]
    private void CreateProcessGroup()
    {
        var selectedCores = Cores.Where(c => c.IsSelected).Select(c => c.Index).ToList();
        if (selectedCores.Count == 0)
        {
            LogMessage = "请先选择核心";
            return;
        }

        var group = new ProcessGroup
        {
            Name = $"进程组 {ProcessGroups.Count + 1}",
            ProcessNames = new ObservableCollection<string>(),
            SelectedCoreIndices = selectedCores,
            PriorityCoreIndex = PriorityCore?.Index,
            BindingMode = SelectedBindingMode,
            ProcessPriority = SelectedPriority
        };

        ProcessGroups.Add(group);
        SelectedProcessGroup = group;
        SaveProcessGroups();
        LogMessage = $"已创建进程组: {group.Name}";
    }

    [RelayCommand]
    private void DeleteProcessGroup(ProcessGroup? group)
    {
        if (group == null) return;

        if (group.IsRunning)
        {
            StopProcessGroup(group);
        }

        ProcessGroups.Remove(group);
        SaveProcessGroups();
        LogMessage = $"已删除进程组: {group.Name}";
    }

    [RelayCommand]
    private void AddProcessToGroup()
    {
        if (SelectedProcessGroup == null)
        {
            LogMessage = "请先选择进程组";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewProcessName))
        {
            LogMessage = "请输入进程名";
            return;
        }

        var processName = NewProcessName.Trim();
        if (!SelectedProcessGroup.ProcessNames.Contains(processName, StringComparer.OrdinalIgnoreCase))
        {
            SelectedProcessGroup.ProcessNames.Add(processName);
            SaveProcessGroups();
            if (SelectedProcessGroup.IsRunning)
            {
                StartProcessGroup(SelectedProcessGroup);
            }
            LogMessage = $"已添加进程: {processName}";
        }
        else
        {
            LogMessage = "进程已存在";
        }

        NewProcessName = string.Empty;
    }

    [RelayCommand]
    private void RemoveProcessFromGroup(string? processName)
    {
        if (SelectedProcessGroup == null || string.IsNullOrEmpty(processName)) return;

        SelectedProcessGroup.ProcessNames.Remove(processName);
        SaveProcessGroups();
        if (SelectedProcessGroup.IsRunning)
        {
            if (SelectedProcessGroup.ProcessNames.Count > 0)
            {
                StartProcessGroup(SelectedProcessGroup);
            }
            else
            {
                StopProcessGroup(SelectedProcessGroup);
            }
        }
        LogMessage = $"已移除进程: {processName}";
    }

    [RelayCommand]
    private void StartProcessGroup(ProcessGroup? group)
    {
        if (group == null || group.ProcessNames.Count == 0)
        {
            LogMessage = "进程组为空";
            return;
        }

        if (group.SelectedCoreIndices.Count == 0)
        {
            LogMessage = $"进程组 {group.Name} 未配置有效核心";
            return;
        }

        var efficiencyCores = CpuInfo != null ? _cpuService.GetEfficiencyCores(CpuInfo) : null;

        _affinityService.StartGroupMonitoring(
            group.Id,
            group.ProcessNames.ToList(),
            group.SelectedCoreIndices.ToList(),
            group.BindingMode,
            group.PriorityCoreIndex,
            group.ProcessPriority,
            ApplyToChildThreads,
            _config.MonitorInterval,
            efficiencyCores,
            processes => Application.Current?.Dispatcher.BeginInvoke(() => SyncGroupMonitoredProcesses(group, processes)),
            status => Application.Current?.Dispatcher.BeginInvoke(() => LogMessage = status));

        group.IsRunning = true;
        group.StatusText = "监控中";
        SaveProcessGroups();
        LogMessage = $"已启动进程组持续监控: {group.Name}";
    }

    private void SyncGroupMonitoredProcesses(ProcessGroup group, IReadOnlyList<ProcessInfo> activeProcesses)
    {
        var activePids = activeProcesses.Select(p => p.ProcessId).ToHashSet();

        // 移除该组中已退出的进程
        var exited = MonitoredProcesses
            .Where(p => p.GroupId == group.Id && !activePids.Contains(p.ProcessId))
            .ToList();
        foreach (var item in exited)
        {
            MonitoredProcesses.Remove(item);
        }

        // 添加新出现的进程
        foreach (var proc in activeProcesses)
        {
            if (!MonitoredProcesses.Any(p => p.GroupId == group.Id && p.ProcessId == proc.ProcessId))
            {
                MonitoredProcesses.Add(new MonitoredProcess
                {
                    ProcessId = proc.ProcessId,
                    ProcessName = proc.ProcessName,
                    WindowTitle = proc.WindowTitle,
                    GroupId = group.Id,
                    AffinityMask = proc.AffinityMask,
                    IsConfigApplied = true,
                    StartTime = DateTime.Now
                });
            }
        }

        group.DetectedProcessCount = activeProcesses.Count;
        group.StatusText = activeProcesses.Count > 0 ? $"运行中 ({activeProcesses.Count})" : "等待进程";
        TotalMonitoredProcesses = MonitoredProcesses.Count;
    }

    [RelayCommand]
    private void StopProcessGroup(ProcessGroup? group)
    {
        if (group == null) return;

        _affinityService.StopGroupMonitoring(group.Id);

        // 移除该组的监控进程
        var toRemove = MonitoredProcesses.Where(p => p.GroupId == group.Id).ToList();
        foreach (var proc in toRemove)
        {
            MonitoredProcesses.Remove(proc);
        }

        group.IsRunning = false;
        group.StatusText = "已停止";
        group.DetectedProcessCount = 0;
        TotalMonitoredProcesses = MonitoredProcesses.Count;
        SaveProcessGroups();
        LogMessage = $"已停止进程组: {group.Name}";
    }

    [RelayCommand]
    private void StartAllProcessGroups()
    {
        foreach (var group in ProcessGroups.Where(g => g.IsEnabled && !g.IsRunning))
        {
            StartProcessGroup(group);
        }
        LogMessage = "已启动所有进程组";
    }

    [RelayCommand]
    private void StopAllProcessGroups()
    {
        foreach (var group in ProcessGroups.Where(g => g.IsRunning))
        {
            StopProcessGroup(group);
        }
        LogMessage = "已停止所有进程组";
    }

    [RelayCommand]
    private void ImportConfig()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "JSON 文件|*.json"
        };
        
        if (dialog.ShowDialog() == true)
        {
            try
            {
                var json = System.IO.File.ReadAllText(dialog.FileName);
                var imported = AppConfig.Import(json);
                
                if (imported != null)
                {
                    _config = imported;
                    LoadConfig();
                    LoadProfiles();
                    LoadProcessGroups();
                    UpdateSelectedCoreCount();
                    _config.Save();
                    LogMessage = "配置已导入";
                }
                else
                {
                    LogMessage = "导入失败：无效的配置文件";
                }
            }
            catch (Exception ex)
            {
                LogMessage = $"导入失败: {ex.Message}";
            }
        }
    }

    public void ToggleMonitoring()
    {
        if (IsRunning) Stop();
        else ApplyConfig();
    }

    private string GetPriorityName(ProcessPriorityLevel priority)
    {
        return priority switch
        {
            ProcessPriorityLevel.Idle => "空闲",
            ProcessPriorityLevel.BelowNormal => "低",
            ProcessPriorityLevel.Normal => "正常",
            ProcessPriorityLevel.AboveNormal => "较高",
            ProcessPriorityLevel.High => "高",
            ProcessPriorityLevel.RealTime => "实时",
            _ => "未知"
        };
    }
    
    private string GetBindingModeName(Models.BindingMode mode)
    {
        return mode switch
        {
            Models.BindingMode.Dynamic => "动态(CPU Sets)",
            Models.BindingMode.Static => "静态",
            Models.BindingMode.D2 => "D2优先核心",
            Models.BindingMode.D3PowerSave => "D3省电",
            Models.BindingMode.RoundRobin => "轮询",
            Models.BindingMode.LoadBalance => "负载均衡",
            _ => "未知"
        };
    }

    // ===== NUMA 初始化与命令 =====

    private void InitializeNuma()
    {
        _numaService.Initialize();
        IsNumaSupported = _numaService.IsNumaSupported;
        NumaTopology = _numaService.GetNumaTopologySummary();

        NumaNodes.Clear();
        foreach (var node in _numaService.NumaNodes)
        {
            NumaNodes.Add(node);
        }

        if (NumaNodes.Count > 0)
        {
            SelectedNumaNode = NumaNodes[0];
        }
    }

    [RelayCommand]
    private void SelectNumaNode(NumaNodeInfo? node)
    {
        if (node == null) return;

        // 选中该 NUMA 节点的所有核心
        BatchUpdateCores(() =>
        {
            foreach (var core in Cores)
            {
                core.IsSelected = node.CoreIndices.Contains(core.Index);
            }
        });

        LogMessage = $"已选择 NUMA {node.NodeId} 的 {node.CoreCount} 个核心";
    }

    [RelayCommand]
    private void ApplyNumaOptimization()
    {
        var suggestion = _numaService.GetGameOptimizationSuggestion();
        
        if (suggestion.RecommendedGameNode.HasValue)
        {
            BatchUpdateCores(() =>
            {
                foreach (var core in Cores)
                {
                    core.IsSelected = suggestion.GameNodeCores.Contains(core.Index);
                }
            });
            LogMessage = suggestion.Reason;
        }
        else
        {
            LogMessage = "系统不支持 NUMA 优化";
        }
    }

    partial void OnSelectedCoreCountChanged(int value)
    {
        // 检查是否跨 NUMA 节点
        var selectedCores = Cores.Where(c => c.IsSelected).Select(c => c.Index);
        CrossNumaWarning = _numaService.GetCrossNumaWarning(selectedCores);
        NotifyHeroStatusChanged();
    }

    // ===== 游戏服务初始化与命令 =====

    private void InitializeGameService()
    {
        _gameService.OnGameStarted += GameService_OnGameStarted;
        _gameService.OnGameStopped += GameService_OnGameStopped;

        if (IsGameMonitorEnabled)
        {
            _gameService.StartGameMonitor();
        }
    }

    private void GameService_OnGameStarted(GameInfo game)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            game.IsRunning = true;
            RunningGamesCount = Games.Count(g => g.IsRunning);
            
            if (game.AutoApply && game.HasConfiguration)
            {
                var (appliedCount, errorMessage) = ApplyGameConfiguration(game);
                if (appliedCount > 0)
                {
                    LogMessage = $"检测到 {game.Name}，已自动应用配置（{appliedCount} 个进程）";
                }
                else if (!string.IsNullOrEmpty(errorMessage))
                {
                    LogMessage = $"检测到 {game.Name}，应用配置失败：{errorMessage}";
                }
            }
        });
    }

    private void GameService_OnGameStopped(GameInfo game)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            game.IsRunning = false;
            RunningGamesCount = Games.Count(g => g.IsRunning);
            LogMessage = $"{game.Name} 已退出";
        });
    }

    private void LoadGames()
    {
        _gameService.LoadGames();
        Games.Clear();
        foreach (var game in _gameService.Games)
        {
            Games.Add(game);
        }
    }

    [RelayCommand]
    private async Task ScanGamesAsync()
    {
        if (IsScanningGames) return;

        IsScanningGames = true;
        LogMessage = "正在扫描游戏库...";

        try
        {
            var scannedGames = await _gameService.ScanAllGamesAsync();

            // 清理此前残留且未配置过的非游戏噪点条目（不误删用户手动添加或已配置方案的游戏）
            int cleanedCount = 0;
            for (int i = Games.Count - 1; i >= 0; i--)
            {
                var existing = Games[i];
                if (!existing.HasConfiguration && GameService.IsNonGameEntry(existing))
                {
                    Games.RemoveAt(i);
                    _gameService.RemoveGame(existing.Id);
                    cleanedCount++;
                }
            }

            int newCount = 0;
            foreach (var game in scannedGames)
            {
                var match = Games.FirstOrDefault(existing => IsDuplicateGame(existing, game));
                if (match == null)
                {
                    Games.Add(game);
                    _gameService.AddGame(game);
                    newCount++;
                }
                else
                {
                    // 为已保存的同款游戏补全图标与归一化路径
                    if (match.GameIcon == null && game.GameIcon != null)
                    {
                        match.GameIcon = game.GameIcon;
                    }
                    if (!string.IsNullOrWhiteSpace(game.ExecutablePath))
                    {
                        match.ExecutablePath = game.ExecutablePath;
                    }
                    if (!string.IsNullOrWhiteSpace(game.InstallPath))
                    {
                        match.InstallPath = game.InstallPath;
                    }
                }
            }

            _ = _gameService.PopulateMissingIconsAsync(Games);
            _gameService.SaveGames();
            LogMessage = cleanedCount > 0
                ? $"扫描完成，发现 {scannedGames.Count} 款游戏，新增 {newCount} 款，清理 {cleanedCount} 项非游戏条目"
                : $"扫描完成，发现 {scannedGames.Count} 款游戏，新增 {newCount} 款";
        }
        catch (Exception ex)
        {
            LogMessage = $"扫描失败: {ex.Message}";
        }
        finally
        {
            IsScanningGames = false;
        }
    }

    private static bool IsDuplicateGame(GameInfo existing, GameInfo candidate)
    {
        if (existing.Platform == candidate.Platform &&
            !string.IsNullOrWhiteSpace(existing.PlatformGameId) &&
            !string.IsNullOrWhiteSpace(candidate.PlatformGameId))
        {
            return existing.PlatformGameId.Equals(candidate.PlatformGameId, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(existing.ExecutablePath) &&
            !string.IsNullOrWhiteSpace(candidate.ExecutablePath))
        {
            return existing.ExecutablePath.Equals(candidate.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(existing.InstallPath) &&
            !string.IsNullOrWhiteSpace(candidate.InstallPath))
        {
            return existing.InstallPath.Equals(candidate.InstallPath, StringComparison.OrdinalIgnoreCase);
        }

        return existing.Platform == candidate.Platform &&
               existing.Name.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private void ConfigureGame(GameInfo? game)
    {
        if (game == null) return;

        // 将当前核心选择应用到游戏配置
        game.SelectedCoreIndices = Cores.Where(c => c.IsSelected).Select(c => c.Index).ToList();
        game.PriorityCoreIndex = PriorityCore?.Index;
        game.BindingMode = SelectedBindingMode;
        game.ProcessPriority = SelectedPriority;
        game.PreferredNumaNode = SelectedNumaNode?.NodeId;
        game.HasConfiguration = true;
        game.NotifyConfigChanged();

        _gameService.SaveGames();
        LogMessage = $"已保存 {game.Name} 的核心配置";
    }

    [RelayCommand]
    private void LoadGameConfiguration(GameInfo? game)
    {
        if (game == null || !game.HasConfiguration) return;

        // 加载游戏配置到当前设置
        BatchUpdateCores(() =>
        {
            foreach (var core in Cores)
            {
                core.IsSelected = game.SelectedCoreIndices.Contains(core.Index);
            }
        });

        if (game.PriorityCoreIndex.HasValue)
        {
            PriorityCore = Cores.FirstOrDefault(c => c.Index == game.PriorityCoreIndex.Value);
        }

        SelectedBindingMode = game.BindingMode;
        SelectedPriority = game.ProcessPriority;
        TargetProcessName = game.ProcessName;
        if (game.GameIcon != null)
        {
            TargetProcessIcon = game.GameIcon;
        }

        if (game.PreferredNumaNode.HasValue)
        {
            SelectedNumaNode = NumaNodes.FirstOrDefault(n => n.NodeId == game.PreferredNumaNode.Value);
        }

        LogMessage = $"已加载 {game.Name} 的配置";
    }

    [RelayCommand]
    private void LaunchGame(GameInfo? game)
    {
        if (game == null) return;

        if (_gameService.LaunchGame(game))
        {
            LogMessage = $"正在启动 {game.Name}...";

            // 如果有配置，预设目标进程
            if (game.HasConfiguration)
            {
                LoadGameConfiguration(game);
            }
        }
        else
        {
            LogMessage = $"启动 {game.Name} 失败";
        }
    }

    [RelayCommand]
    private void RemoveGame(GameInfo? game)
    {
        if (game == null) return;

        Games.Remove(game);
        _gameService.RemoveGame(game.Id);
        _gameService.SaveGames();
        LogMessage = $"已移除 {game.Name}";
    }

    /// <summary>
    /// 当 IsGameMonitorEnabled 属性变化时自动调用
    /// 处理游戏监控的启动/停止逻辑
    /// </summary>
    partial void OnIsGameMonitorEnabledChanged(bool value)
    {
        if (value)
        {
            _gameService.StartGameMonitor();
            LogMessage = "游戏监控已启动";
        }
        else
        {
            _gameService.StopGameMonitor();
            LogMessage = "游戏监控已停止";
        }
    }

    private (int AppliedCount, string? LastError) ApplyGameConfiguration(GameInfo game)
    {
        if (string.IsNullOrEmpty(game.ProcessName)) return (0, "未配置进程名");

        var processes = _processService.FindProcessesByName(game.ProcessName);
        if (processes.Count == 0) return (0, "未找到目标进程");
        if (game.SelectedCoreIndices.Count == 0) return (0, "未选择有效核心");

        var efficiencyCores = CpuInfo != null ? _cpuService.GetEfficiencyCores(CpuInfo) : null;
        int appliedCount = 0;
        string? lastError = null;

        foreach (var proc in processes)
        {
            if (_affinityService.ApplyPolicyToProcess(
                proc.ProcessId,
                game.SelectedCoreIndices,
                game.BindingMode,
                game.PriorityCoreIndex,
                ApplyToChildThreads,
                efficiencyCores,
                null,
                out var error,
                out _))
            {
                appliedCount++;
                if (game.ProcessPriority >= ProcessPriorityLevel.AboveNormal)
                {
                    _affinityService.SetProcessIoPriority(proc.ProcessId, AffinityService.IO_PRIORITY_HIGH);
                }
            }
            else
            {
                lastError = error;
            }
            _affinityService.SetProcessPriority(proc.ProcessId, game.ProcessPriority);
        }

        return (appliedCount, lastError);
    }

    // ===== 侧边栏轻量核心热力矩阵采样（最小化时自动暂停，零后台浪费） =====
    private float[]? _telemetryUsageBuffer;

    public void SetWindowVisibility(bool visible)
    {
        if (visible)
        {
            _telemetryUsageBuffer ??= new float[Environment.ProcessorCount];
            _affinityService.SamplePerCoreUsage(_telemetryUsageBuffer);
            _miniTelemetryTimer.Start();
            if (IsRunning)
            {
                StatsTimer_Tick(null, EventArgs.Empty);
                _statsTimer.Start();
            }
        }
        else
        {
            _miniTelemetryTimer.Stop();
            _statsTimer.Stop();
        }
    }

    private void MiniTelemetryTimer_Tick(object? sender, EventArgs e)
    {
        if (Cores.Count == 0) return;

        _telemetryUsageBuffer ??= new float[Environment.ProcessorCount];
        var usages = _affinityService.SamplePerCoreUsage(_telemetryUsageBuffer);
        if (usages.Length == 0) return;

        double sum = 0;
        int counted = 0;
        foreach (var core in Cores)
        {
            if (core.Index >= 0 && core.Index < usages.Length)
            {
                core.Usage = usages[core.Index];
                sum += usages[core.Index];
                counted++;
            }
        }

        if (counted > 0)
        {
            OverallCpuLoad = sum / counted;
        }
    }

    // ===== Clash 风格分流规则引擎管理 =====

    private void InitializeRuleEngine()
    {
        _ruleEngineService.OnRuleHitsUpdated += RuleEngine_OnRuleHitsUpdated;
        _ruleEngineService.OnStatusMessage += RuleEngine_OnStatusMessage;

        var loaded = _ruleEngineService.LoadRules();
        Rules.Clear();
        foreach (var rule in loaded)
        {
            Rules.Add(rule);
        }
        ReindexRules();
        RulesYamlText = RoutingRule.SerializeToYaml(Rules);
    }

    private void RuleEngine_OnRuleHitsUpdated(Dictionary<string, int> hitCounts, int managedCount)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            foreach (var rule in Rules)
            {
                rule.MatchedCount = hitCounts.GetValueOrDefault(rule.Id);
            }
            RuleEngineManagedCount = managedCount;
        });
    }

    private void RuleEngine_OnStatusMessage(string msg)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => LogMessage = msg);
    }

    partial void OnIsRuleEngineEnabledChanged(bool value)
    {
        if (value && CpuInfo != null)
        {
            _ruleEngineService.UpdateRules(Rules);
            _ruleEngineService.Start(CpuInfo, ApplyToChildThreads);
            if (!_isInitializing)
            {
                LogMessage = $"分流规则引擎已启动（共 {Rules.Count(r => r.IsEnabled)} 条启用规则）";
            }
        }
        else
        {
            _ruleEngineService.Stop();
            RuleEngineManagedCount = 0;
            foreach (var rule in Rules) rule.MatchedCount = 0;
            if (!_isInitializing)
            {
                LogMessage = "分流规则引擎已停止";
            }
        }

        if (!_isInitializing)
        {
            _config.EnableRuleEngine = value;
            _config.Save();
        }
    }

    private void ReindexRules()
    {
        for (int i = 0; i < Rules.Count; i++)
        {
            Rules[i].OrderIndex = i + 1;
        }
    }

    private void SyncAndSaveRules()
    {
        ReindexRules();
        _ruleEngineService.UpdateRules(Rules);
        _ruleEngineService.SaveRules(Rules);
        RulesYamlText = RoutingRule.SerializeToYaml(Rules);
    }

    [RelayCommand]
    private void SetRuleSubView(object? param)
    {
        if (param is int idx) RuleSubViewIndex = idx;
        else if (param is string s && int.TryParse(s, out int parsed)) RuleSubViewIndex = parsed;
    }

    [RelayCommand]
    private void AddRule()
    {
        if (NewRuleMatchType != RuleMatchType.MatchAll && string.IsNullOrWhiteSpace(NewRulePattern))
        {
            LogMessage = "请填写匹配内容（或点击右侧选择程序）";
            return;
        }

        var rule = new RoutingRule
        {
            MatchType = NewRuleMatchType,
            Pattern = NewRuleMatchType == RuleMatchType.MatchAll ? string.Empty : NewRulePattern.Trim(),
            Policy = NewRulePolicy,
            Note = NewRuleNote.Trim(),
            IsEnabled = true
        };

        // 保持 MATCH 兜底规则始终位于列表底部
        int matchIdx = -1;
        for (int i = 0; i < Rules.Count; i++)
        {
            if (Rules[i].MatchType == RuleMatchType.MatchAll)
            {
                matchIdx = i;
                break;
            }
        }

        if (rule.MatchType != RuleMatchType.MatchAll && matchIdx >= 0)
        {
            Rules.Insert(matchIdx, rule);
        }
        else
        {
            Rules.Add(rule);
        }

        SyncAndSaveRules();
        NewRulePattern = string.Empty;
        NewRuleNote = string.Empty;
        LogMessage = $"已添加规则：{rule.MatchTypeBadgeText} → {rule.PolicyDisplayName}";
    }

    [RelayCommand]
    private void PickProcessForRule()
    {
        var selector = new ProcessSelectorWindow
        {
            Owner = Application.Current.MainWindow
        };

        if (selector.ShowDialog() == true && !string.IsNullOrEmpty(selector.SelectedProcessName))
        {
            NewRuleMatchType = RuleMatchType.ProcessName;
            NewRulePattern = selector.SelectedProcessName;
        }
    }

    [RelayCommand]
    private void ToggleRuleEnabled(RoutingRule? rule)
    {
        if (rule == null) return;
        rule.IsEnabled = !rule.IsEnabled;
        if (!rule.IsEnabled) rule.MatchedCount = 0;
        SyncAndSaveRules();
    }

    [RelayCommand]
    private void MoveRuleUp(RoutingRule? rule)
    {
        if (rule == null) return;
        int idx = Rules.IndexOf(rule);
        if (idx <= 0) return;

        Rules.Move(idx, idx - 1);
        SyncAndSaveRules();
    }

    [RelayCommand]
    private void MoveRuleDown(RoutingRule? rule)
    {
        if (rule == null) return;
        int idx = Rules.IndexOf(rule);
        if (idx < 0 || idx >= Rules.Count - 1) return;

        Rules.Move(idx, idx + 1);
        SyncAndSaveRules();
    }

    [RelayCommand]
    private void DeleteRule(RoutingRule? rule)
    {
        if (rule == null) return;
        Rules.Remove(rule);
        SyncAndSaveRules();
        LogMessage = $"已删除规则：{rule.DisplayPattern}";
    }

    [RelayCommand]
    private void ApplyYamlRules()
    {
        if (!RoutingRule.TryParseYaml(RulesYamlText, out var parsed, out var err))
        {
            YamlValidationError = err;
            LogMessage = $"YAML 校验失败：{err}";
            return;
        }

        YamlValidationError = null;
        Rules.Clear();
        foreach (var item in parsed)
        {
            Rules.Add(item);
        }
        SyncAndSaveRules();
        RuleSubViewIndex = 0;
        LogMessage = $"已应用 {Rules.Count} 条 YAML 分流规则";
    }

    [RelayCommand]
    private void ResetDefaultRules()
    {
        Rules.Clear();
        foreach (var item in RoutingRule.CreateDefaultRules())
        {
            Rules.Add(item);
        }
        YamlValidationError = null;
        SyncAndSaveRules();
        LogMessage = "已恢复推荐分流规则模板";
    }

    [RelayCommand]
    private void ImportRulesYaml()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "YAML 规则文件|*.yaml;*.yml;*.txt|所有文件|*.*"
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                var text = System.IO.File.ReadAllText(dialog.FileName);
                if (!RoutingRule.TryParseYaml(text, out var parsed, out var err))
                {
                    YamlValidationError = err;
                    LogMessage = $"导入规则失败：{err}";
                    return;
                }

                YamlValidationError = null;
                Rules.Clear();
                foreach (var item in parsed) Rules.Add(item);
                SyncAndSaveRules();
                LogMessage = $"已导入 {Rules.Count} 条分流规则";
            }
            catch (Exception ex)
            {
                LogMessage = $"读取规则文件失败: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private void ExportRulesYaml()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "YAML 规则文件|*.yaml",
            FileName = "thread_optimization_rules.yaml"
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                var yaml = RoutingRule.SerializeToYaml(Rules);
                System.IO.File.WriteAllText(dialog.FileName, yaml);
                LogMessage = "分流规则已导出";
            }
            catch (Exception ex)
            {
                LogMessage = $"导出规则失败: {ex.Message}";
            }
        }
    }

    public void Cleanup()
    {
        // 停止所有定时器
        _autoScanTimer.Stop();
        _statsTimer.Stop();
        _miniTelemetryTimer.Stop();
        
        // 取消核心事件订阅
        UnsubscribeCoreEvents();
        
        // 取消游戏服务与规则引擎事件
        _gameService.OnGameStarted -= GameService_OnGameStarted;
        _gameService.OnGameStopped -= GameService_OnGameStopped;
        _ruleEngineService.OnRuleHitsUpdated -= RuleEngine_OnRuleHitsUpdated;
        _ruleEngineService.OnStatusMessage -= RuleEngine_OnStatusMessage;
        
        // 停止服务（含单进程监控、全部进程组监控、规则引擎与游戏监控）
        _affinityService.StopMonitoring();
        _affinityService.StopAllGroupMonitoring();
        _ruleEngineService.Stop();
        _gameService.StopGameMonitor();
        
        // 保存配置
        _gameService.SaveGames();
        _ruleEngineService.SaveRules(Rules);
        SaveConfig();
        SaveProcessGroups();
        
        // 释放资源
        _ruleEngineService.Dispose();
        _gameService.Dispose();
        
        // 清理集合
        Cores.Clear();
        AvailablePriorityCores.Clear();
        ProcessGroups.Clear();
        MonitoredProcesses.Clear();
        Games.Clear();
        Rules.Clear();
        NumaNodes.Clear();
        Profiles.Clear();
        Presets.Clear();
    }
}
