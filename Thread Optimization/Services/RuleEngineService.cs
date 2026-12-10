using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ThreadOptimization.Models;

namespace ThreadOptimization.Services;

/// <summary>
/// 类 Clash 顺序匹配 CPU 分流规则引擎（自上而下匹配，命中首条生效）
/// </summary>
public class RuleEngineService : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(
        IntPtr hProcess,
        int dwFlags,
        StringBuilder lpExeName,
        ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    // 永远排除受保护和桌面关键基础进程，防止误干预导致画面/声音卡顿
    private static readonly HashSet<string> ProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services", "lsass",
        "svchost", "dwm", "explorer", "sihost", "taskhostw", "ctfmon", "audiodg",
        "fontdrvhost", "WmiPrvSE", "SecurityHealthService", "MsMpEng", "NisSrv",
        "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost",
        "RuntimeBroker", "conhost", "dllhost", "spoolsv"
    };

    private sealed class CompiledRule
    {
        public required RoutingRule Source { get; init; }
        public Regex? CompiledRegex { get; init; }
        public string NormalizedName { get; init; } = string.Empty;
    }

    private readonly AffinityService _affinityService;
    private readonly CpuService _cpuService;
    private readonly string _rulesPath;
    private readonly object _rulesLock = new();

    private List<CompiledRule> _compiledRules = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _rulesDirty;
    private bool _disposed;

    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;

    public event Action<Dictionary<string, int>, int>? OnRuleHitsUpdated;
    public event Action<string>? OnStatusMessage;

    public RuleEngineService(AffinityService affinityService, CpuService cpuService)
    {
        _affinityService = affinityService;
        _cpuService = cpuService;
        _rulesPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ThreadOptimization",
            "rules.yaml");
    }

    /// <summary>
    /// 从本地 rules.yaml 加载规则（首次运行自动初始化开箱规则模板）
    /// </summary>
    public List<RoutingRule> LoadRules()
    {
        try
        {
            if (File.Exists(_rulesPath))
            {
                var yaml = File.ReadAllText(_rulesPath, Encoding.UTF8);
                if (RoutingRule.TryParseYaml(yaml, out var parsed, out _))
                {
                    UpdateRules(parsed);
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"加载分流规则失败: {ex.Message}");
        }

        var defaults = RoutingRule.CreateDefaultRules();
        UpdateRules(defaults);
        SaveRules(defaults);
        return defaults;
    }

    /// <summary>
    /// 将当前规则持久化为标准 YAML 文件
    /// </summary>
    public void SaveRules(IEnumerable<RoutingRule> rules)
    {
        try
        {
            var dir = Path.GetDirectoryName(_rulesPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var yaml = RoutingRule.SerializeToYaml(rules);
            File.WriteAllText(_rulesPath, yaml, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"保存分流规则失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 热更新规则列表（会触发下一轮按新优先级重新评估已运行进程）
    /// </summary>
    public void UpdateRules(IEnumerable<RoutingRule> rules)
    {
        var compiled = new List<CompiledRule>();
        foreach (var rule in rules)
        {
            if (!rule.IsEnabled) continue;

            Regex? regex = null;
            if (rule.MatchType == RuleMatchType.ProcessRegex && !string.IsNullOrWhiteSpace(rule.Pattern))
            {
                try
                {
                    regex = new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
                }
                catch
                {
                    continue;
                }
            }

            var normalizedName = rule.Pattern.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? rule.Pattern[..^4]
                : rule.Pattern;

            compiled.Add(new CompiledRule
            {
                Source = rule,
                CompiledRegex = regex,
                NormalizedName = normalizedName
            });
        }

        lock (_rulesLock)
        {
            _compiledRules = compiled;
            _rulesDirty = true;
        }
    }

    /// <summary>
    /// 启动后台顺序匹配分流循环
    /// </summary>
    public void Start(CpuInfo cpuInfo, bool applyToChildThreads, int intervalMs = 2000)
    {
        Stop();

        var highPerfCores = _cpuService.GetHighPerformanceCores(cpuInfo);
        var efficiencyCores = _cpuService.GetEfficiencyCores(cpuInfo);
        var allCores = cpuInfo.Cores.Select(c => c.Index).ToList();

        // 若当前 CPU 无独立能效核，省电策略取后半段核心
        if (efficiencyCores.Count == 0 && allCores.Count > 1)
        {
            efficiencyCores = allCores.Skip(allCores.Count / 2).ToList();
        }
        else if (efficiencyCores.Count == 0)
        {
            efficiencyCores = allCores;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        int selfPid = Environment.ProcessId;

        _loopTask = Task.Run(async () =>
        {
            var pidPathCache = new Dictionary<int, string>();
            var appliedByPid = new Dictionary<int, (string RuleId, RulePolicyType Policy)>();
            var hitCounts = new Dictionary<string, int>();
            var lastHitCounts = new Dictionary<string, int>();
            var alivePids = new HashSet<int>();
            var deadPids = new List<int>();
            var lightweightProcs = new List<(int Pid, string Name)>(192);
            var pathBuffer = new StringBuilder(512);
            int lastManagedCount = -1;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    List<CompiledRule> rulesSnapshot;
                    bool needResetApplied;
                    lock (_rulesLock)
                    {
                        rulesSnapshot = _compiledRules;
                        needResetApplied = _rulesDirty;
                        _rulesDirty = false;
                    }

                    if (needResetApplied)
                    {
                        appliedByPid.Clear();
                        lastManagedCount = -1;
                    }

                    hitCounts.Clear();
                    alivePids.Clear();
                    int managedCount = 0;

                    bool needPaths = false;
                    bool needTitles = false;
                    for (int i = 0; i < rulesSnapshot.Count; i++)
                    {
                        var mt = rulesSnapshot[i].Source.MatchType;
                        if (mt == RuleMatchType.ProcessPath) needPaths = true;
                        else if (mt == RuleMatchType.WindowTitle) needTitles = true;
                    }

                    void EvaluateProcess(int pid, string procName, string? windowTitle)
                    {
                        if (pid == selfPid || pid <= 4) return;
                        if (ProtectedSystemProcesses.Contains(procName)) return;

                        alivePids.Add(pid);

                        string? exePath = null;
                        if (needPaths)
                        {
                            if (!pidPathCache.TryGetValue(pid, out exePath))
                            {
                                exePath = TryGetProcessPath(pid, pathBuffer);
                                pidPathCache[pid] = exePath;
                            }
                        }

                        // 自上而下顺序匹配，命中第一条即停止
                        CompiledRule? matched = null;
                        for (int i = 0; i < rulesSnapshot.Count; i++)
                        {
                            var rule = rulesSnapshot[i];
                            if (IsMatch(rule, procName, exePath, windowTitle))
                            {
                                matched = rule;
                                break;
                            }
                        }

                        if (matched == null) return;

                        var ruleObj = matched.Source;
                        hitCounts[ruleObj.Id] = hitCounts.GetValueOrDefault(ruleObj.Id) + 1;

                        if (ruleObj.Policy == RulePolicyType.SystemDefault)
                        {
                            appliedByPid[pid] = (ruleObj.Id, ruleObj.Policy);
                            return;
                        }

                        managedCount++;

                        // 若该 PID 已经应用过相同的规则与策略，则跳过避免重复系统调用
                        if (appliedByPid.TryGetValue(pid, out var prev) &&
                            prev.RuleId == ruleObj.Id &&
                            prev.Policy == ruleObj.Policy)
                        {
                            return;
                        }

                        if (ApplyRulePolicy(pid, ruleObj.Policy, highPerfCores, efficiencyCores, allCores, applyToChildThreads))
                        {
                            appliedByPid[pid] = (ruleObj.Id, ruleObj.Policy);
                            OnStatusMessage?.Invoke($"规则命中 {procName} → {ruleObj.PolicyDisplayName}");
                        }
                    }

                    if (!needTitles)
                    {
                        // 无窗口标题规则时使用轻量 Toolhelp32 快照，完全避免 Process.GetProcesses() 的全线程堆分配
                        ProcessService.EnumerateProcessesLightweight(lightweightProcs);
                        for (int i = 0; i < lightweightProcs.Count; i++)
                        {
                            var (pid, procName) = lightweightProcs[i];
                            if (pid == selfPid || pid <= 4) continue;
                            if (ProcessService.TryGetProcessSessionId(pid, out int sid) && sid == 0) continue;
                            EvaluateProcess(pid, procName, null);
                        }
                    }
                    else
                    {
                        foreach (var process in Process.GetProcesses())
                        {
                            try
                            {
                                int pid = process.Id;
                                if (pid == selfPid || process.SessionId == 0) continue;

                                string procName = process.ProcessName;
                                string windowTitle;
                                try { windowTitle = process.MainWindowTitle; } catch { windowTitle = string.Empty; }

                                EvaluateProcess(pid, procName, windowTitle);
                            }
                            catch
                            {
                                // 跳过无权限或已退出的进程
                            }
                            finally
                            {
                                process.Dispose();
                            }
                        }
                    }

                    // 清理已退出进程缓存（复用 deadPids，避免 LINQ ToList 分配）
                    deadPids.Clear();
                    foreach (var pid in pidPathCache.Keys)
                    {
                        if (!alivePids.Contains(pid)) deadPids.Add(pid);
                    }
                    for (int i = 0; i < deadPids.Count; i++) pidPathCache.Remove(deadPids[i]);

                    deadPids.Clear();
                    foreach (var pid in appliedByPid.Keys)
                    {
                        if (!alivePids.Contains(pid)) deadPids.Add(pid);
                    }
                    for (int i = 0; i < deadPids.Count; i++) appliedByPid.Remove(deadPids[i]);

                    // 仅当命中统计变化时通知 UI，避免无变化时持续投递 Dispatcher 闭包
                    bool statsChanged = managedCount != lastManagedCount || hitCounts.Count != lastHitCounts.Count;
                    if (!statsChanged)
                    {
                        foreach (var kv in hitCounts)
                        {
                            if (!lastHitCounts.TryGetValue(kv.Key, out int prevVal) || prevVal != kv.Value)
                            {
                                statsChanged = true;
                                break;
                            }
                        }
                    }

                    if (statsChanged)
                    {
                        lastManagedCount = managedCount;
                        lastHitCounts.Clear();
                        foreach (var kv in hitCounts) lastHitCounts[kv.Key] = kv.Value;
                        OnRuleHitsUpdated?.Invoke(new Dictionary<string, int>(hitCounts), managedCount);
                    }

                    await Task.Delay(Math.Max(1500, intervalMs), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    OnStatusMessage?.Invoke($"规则引擎异常: {ex.Message}");
                    await Task.Delay(3000, token);
                }
            }
        }, token);
    }

    /// <summary>
    /// 停止后台分流引擎
    /// </summary>
    public void Stop()
    {
        var cts = _cts;
        var task = _loopTask;
        _cts = null;
        _loopTask = null;

        try
        {
            cts?.Cancel();
            if (task != null && !task.IsCompleted)
            {
                task.Wait(TimeSpan.FromMilliseconds(500));
            }
        }
        catch
        {
            // 忽略取消异常
        }
        finally
        {
            cts?.Dispose();
        }
    }

    private bool ApplyRulePolicy(
        int pid,
        RulePolicyType policy,
        List<int> highPerfCores,
        List<int> efficiencyCores,
        List<int> allCores,
        bool applyToChildThreads)
    {
        return policy switch
        {
            RulePolicyType.GameBoost => ApplyPolicyInternal(
                pid, highPerfCores, Models.BindingMode.Dynamic,
                ProcessPriorityLevel.High, AffinityService.IO_PRIORITY_HIGH,
                applyToChildThreads, efficiencyCores),

            RulePolicyType.LockPCore => ApplyPolicyInternal(
                pid, highPerfCores, Models.BindingMode.Static,
                ProcessPriorityLevel.High, AffinityService.IO_PRIORITY_HIGH,
                applyToChildThreads, efficiencyCores),

            RulePolicyType.Efficiency => ApplyPolicyInternal(
                pid, efficiencyCores, Models.BindingMode.D3PowerSave,
                ProcessPriorityLevel.BelowNormal, AffinityService.IO_PRIORITY_LOW,
                applyToChildThreads, efficiencyCores),

            RulePolicyType.FullPower => ApplyPolicyInternal(
                pid, allCores, Models.BindingMode.Dynamic,
                ProcessPriorityLevel.Normal, AffinityService.IO_PRIORITY_NORMAL,
                applyToChildThreads, efficiencyCores),

            _ => true
        };
    }

    private bool ApplyPolicyInternal(
        int pid,
        IReadOnlyList<int> cores,
        Models.BindingMode mode,
        ProcessPriorityLevel priority,
        int ioPriority,
        bool applyToThreads,
        IReadOnlyCollection<int> efficiencyCores)
    {
        if (!_affinityService.ApplyPolicyToProcess(
            pid, cores, mode, null, applyToThreads, efficiencyCores, null, out _, out _))
        {
            return false;
        }

        _affinityService.SetProcessPriority(pid, priority);
        _affinityService.SetProcessIoPriority(pid, ioPriority);
        return true;
    }

    private static bool IsMatch(CompiledRule rule, string processName, string? exePath, string? windowTitle)
    {
        return rule.Source.MatchType switch
        {
            RuleMatchType.MatchAll => true,
            RuleMatchType.ProcessName => processName.Equals(rule.NormalizedName, StringComparison.OrdinalIgnoreCase),
            RuleMatchType.ProcessKeyword => processName.Contains(rule.Source.Pattern, StringComparison.OrdinalIgnoreCase),
            RuleMatchType.ProcessPath => !string.IsNullOrEmpty(exePath) &&
                                         exePath.Contains(rule.Source.Pattern, StringComparison.OrdinalIgnoreCase),
            RuleMatchType.WindowTitle => !string.IsNullOrEmpty(windowTitle) &&
                                         windowTitle.Contains(rule.Source.Pattern, StringComparison.OrdinalIgnoreCase),
            RuleMatchType.ProcessRegex => rule.CompiledRegex != null && SafeRegexMatch(rule.CompiledRegex, processName),
            _ => false
        };
    }

    private static bool SafeRegexMatch(Regex regex, string input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string TryGetProcessPath(int processId, StringBuilder reusableBuffer)
    {
        IntPtr hProcess = IntPtr.Zero;
        try
        {
            hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (hProcess == IntPtr.Zero) return string.Empty;

            reusableBuffer.Clear();
            if (reusableBuffer.Capacity < 512) reusableBuffer.EnsureCapacity(512);
            int size = reusableBuffer.Capacity;
            if (QueryFullProcessImageName(hProcess, 0, reusableBuffer, ref size) && size > 0)
            {
                return reusableBuffer.ToString(0, size);
            }
        }
        catch
        {
            // 忽略受保护进程
        }
        finally
        {
            if (hProcess != IntPtr.Zero)
            {
                CloseHandle(hProcess);
            }
        }
        return string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        OnRuleHitsUpdated = null;
        OnStatusMessage = null;
        GC.SuppressFinalize(this);
    }
}
