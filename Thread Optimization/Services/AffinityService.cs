using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ThreadOptimization.Models;

namespace ThreadOptimization.Services;

/// <summary>
/// CPU 亲和性、CPU Sets 与线程调度管理服务
/// </summary>
public class AffinityService
{
    #region Win32 / Native API

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr hProcess, out UIntPtr lpProcessAffinityMask, out UIntPtr lpSystemAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessAffinityMask(IntPtr hProcess, UIntPtr dwProcessAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint dwDesiredAccess, bool bInheritHandle, int dwThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessPriorityBoost(IntPtr hProcess, bool disablePriorityBoost);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadIdealProcessorEx(
        IntPtr hThread,
        ref PROCESSOR_NUMBER lpIdealProcessor,
        out PROCESSOR_NUMBER lpPreviousIdealProcessor);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemCpuSetInformation(
        IntPtr Information,
        uint BufferLength,
        out uint ReturnedLength,
        IntPtr Process,
        uint Flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessDefaultCpuSets(
        IntPtr Process,
        uint[]? CpuSetIds,
        uint CpuSetIdCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadSelectedCpuSets(
        IntPtr Thread,
        uint[]? CpuSetIds,
        uint CpuSetIdCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int ProcessInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE ProcessInformation,
        uint ProcessInformationSize);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        ref int processInformation,
        int processInformationLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int SystemInformationClass,
        IntPtr SystemInformation,
        int SystemInformationLength,
        out int ReturnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESSOR_NUMBER
    {
        public ushort Group;
        public byte Number;
        public byte Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_CPU_SET_INFORMATION
    {
        public uint Size;
        public uint Type;
        public uint Id;
        public ushort Group;
        public byte LogicalProcessorIndex;
        public byte CoreIndex;
        public byte LastLevelCacheIndex;
        public byte NumaNodeIndex;
        public byte EfficiencyClass;
        public byte AllFlags;
        public uint Reserved;
        public ulong AllocationTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
        public uint Reserved;
    }

    private const uint PROCESS_SET_INFORMATION = 0x0200;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_SET_LIMITED_INFORMATION = 0x2000;
    private const uint THREAD_SET_INFORMATION = 0x0020;
    private const uint THREAD_QUERY_INFORMATION = 0x0040;
    private const uint THREAD_SET_LIMITED_INFORMATION = 0x0400;

    private const int ProcessIoPriority = 33;
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
    private const int SystemProcessorPerformanceInformation = 8;

    // IO 优先级常量
    public const int IO_PRIORITY_VERY_LOW = 0;
    public const int IO_PRIORITY_LOW = 1;
    public const int IO_PRIORITY_NORMAL = 2;
    public const int IO_PRIORITY_HIGH = 3;

    #endregion

    private readonly ProcessService _processService;
    private readonly Lazy<Dictionary<int, uint>> _cpuSetIdMap;
    private readonly object _usageLock = new();
    private readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, Task Task)> _groupMonitors = new();

    private SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[]? _lastPerfSnapshot;
    private SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[]? _currentPerfSnapshot;
    private bool _hasPerfBaseline;
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private int _roundRobinIndex;

    public RunStatistics Statistics { get; } = new();

    public AffinityService(ProcessService processService)
    {
        _processService = processService;
        _cpuSetIdMap = new Lazy<Dictionary<int, uint>>(LoadSystemCpuSetIds);
    }

    /// <summary>
    /// 查询系统 CPU Sets 映射（逻辑核心索引 -> CpuSetId）
    /// </summary>
    private static Dictionary<int, uint> LoadSystemCpuSetIds()
    {
        var map = new Dictionary<int, uint>();
        try
        {
            GetSystemCpuSetInformation(IntPtr.Zero, 0, out uint requiredLength, IntPtr.Zero, 0);
            if (requiredLength == 0)
                return map;

            IntPtr buffer = Marshal.AllocHGlobal((int)requiredLength);
            try
            {
                if (!GetSystemCpuSetInformation(buffer, requiredLength, out uint returnedLength, IntPtr.Zero, 0))
                    return map;

                int offset = 0;
                int minSize = Marshal.SizeOf<SYSTEM_CPU_SET_INFORMATION>();

                while (offset + minSize <= returnedLength)
                {
                    var entry = Marshal.PtrToStructure<SYSTEM_CPU_SET_INFORMATION>(buffer + offset);
                    if (entry.Size == 0) break;

                    if (entry.Type == 0) // CpuSetInformation
                    {
                        int logicalIndex = entry.Group * 64 + entry.LogicalProcessorIndex;
                        map[logicalIndex] = entry.Id;
                    }

                    offset += (int)entry.Size;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            // 旧版系统或不支持 CPU Sets 时返回空表，自动回退硬亲和性
        }
        return map;
    }

    /// <summary>
    /// 将逻辑核心索引转换为 CPU Set ID 列表
    /// </summary>
    private uint[] ResolveCpuSetIds(IEnumerable<int> coreIndices)
    {
        var map = _cpuSetIdMap.Value;
        if (map.Count == 0) return Array.Empty<uint>();

        var ids = new List<uint>();
        foreach (var index in coreIndices)
        {
            if (map.TryGetValue(index, out uint cpuSetId))
            {
                ids.Add(cpuSetId);
            }
        }
        return ids.ToArray();
    }

    /// <summary>
    /// 使用 NtQuerySystemInformation 轻量采样每个逻辑核心的 CPU 使用率（0-100，复用双缓冲实现零托管/非托管分配抖动）
    /// </summary>
    public float[] SamplePerCoreUsage(float[]? reuseBuffer = null)
    {
        int processorCount = Environment.ProcessorCount;
        var usages = (reuseBuffer != null && reuseBuffer.Length >= processorCount)
            ? reuseBuffer
            : new float[processorCount];
        Array.Clear(usages, 0, processorCount);

        try
        {
            int structSize = Marshal.SizeOf<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>();
            int bufferSize = structSize * processorCount;

            lock (_usageLock)
            {
                if (_currentPerfSnapshot == null || _currentPerfSnapshot.Length != processorCount)
                {
                    _currentPerfSnapshot = new SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[processorCount];
                    _lastPerfSnapshot = new SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[processorCount];
                    _hasPerfBaseline = false;
                }

                var handle = GCHandle.Alloc(_currentPerfSnapshot, GCHandleType.Pinned);
                int status;
                int returnLength;
                try
                {
                    status = NtQuerySystemInformation(
                        SystemProcessorPerformanceInformation,
                        handle.AddrOfPinnedObject(),
                        bufferSize,
                        out returnLength);
                }
                finally
                {
                    handle.Free();
                }

                if (status != 0 || returnLength < structSize)
                    return usages;

                int count = Math.Min(processorCount, returnLength / structSize);
                if (_hasPerfBaseline && _lastPerfSnapshot != null)
                {
                    for (int i = 0; i < count; i++)
                    {
                        long idleDelta = _currentPerfSnapshot[i].IdleTime - _lastPerfSnapshot[i].IdleTime;
                        long kernelDelta = _currentPerfSnapshot[i].KernelTime - _lastPerfSnapshot[i].KernelTime;
                        long userDelta = _currentPerfSnapshot[i].UserTime - _lastPerfSnapshot[i].UserTime;

                        // Windows KernelTime 包含 IdleTime
                        long totalDelta = kernelDelta + userDelta;
                        if (totalDelta > 0)
                        {
                            long busyDelta = Math.Max(0, totalDelta - idleDelta);
                            usages[i] = (float)Math.Clamp(busyDelta * 100.0 / totalDelta, 0.0, 100.0);
                        }
                    }
                }

                // 交换双缓冲数组，避免每轮重新分配
                (_lastPerfSnapshot, _currentPerfSnapshot) = (_currentPerfSnapshot, _lastPerfSnapshot);
                _hasPerfBaseline = true;
            }
        }
        catch
        {
            // 采样失败时返回全 0，由调用方安全退化
        }

        return usages;
    }

    /// <summary>
    /// 设置进程的硬 CPU 亲和性
    /// </summary>
    public bool SetProcessAffinity(int processId, long affinityMask)
    {
        return SetProcessAffinity(processId, affinityMask, out _);
    }

    /// <summary>
    /// 设置进程的硬 CPU 亲和性并返回失败原因
    /// </summary>
    public bool SetProcessAffinity(int processId, long affinityMask, out string? errorMessage)
    {
        errorMessage = null;
        if (affinityMask == 0)
        {
            errorMessage = "未选择有效的处理器组 0 核心";
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            // 清除先前可能存在的 CPU Sets 软约束，避免与硬亲和性冲突
            TryClearProcessCpuSets(process.Handle);
            process.ProcessorAffinity = (IntPtr)affinityMask;
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            errorMessage = "拒绝访问（可能受反作弊或系统保护）";
            Debug.WriteLine($"设置亲和性失败 [{processId}]: {errorMessage}");
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            Debug.WriteLine($"设置亲和性失败 [{processId}]: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 使用 Windows CPU Sets 设置进程软亲和性（跨处理器组、允许内核弹性调度）
    /// </summary>
    public bool SetProcessCpuSets(int processId, IReadOnlyList<int> coreIndices, out string? errorMessage)
    {
        errorMessage = null;
        var cpuSetIds = ResolveCpuSetIds(coreIndices);
        if (cpuSetIds.Length == 0)
        {
            errorMessage = "当前系统不支持 CPU Sets 或核心列表为空";
            return false;
        }

        IntPtr hProcess = IntPtr.Zero;
        try
        {
            hProcess = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_SET_LIMITED_INFORMATION | PROCESS_QUERY_INFORMATION, false, processId);
            if (hProcess == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                errorMessage = err == 5 ? "拒绝访问（可能受反作弊或系统保护）" : $"打开进程失败 (Win32={err})";
                return false;
            }

            // 如果之前被硬亲和性锁死过，先放开到系统全掩码，再交由 CPU Sets 软约束引导
            if (GetProcessAffinityMask(hProcess, out UIntPtr procMask, out UIntPtr sysMask) && procMask != sysMask)
            {
                SetProcessAffinityMask(hProcess, sysMask);
            }

            if (!SetProcessDefaultCpuSets(hProcess, cpuSetIds, (uint)cpuSetIds.Length))
            {
                int err = Marshal.GetLastWin32Error();
                errorMessage = err == 5 ? "拒绝访问（可能受反作弊或系统保护）" : $"SetProcessDefaultCpuSets 失败 (Win32={err})";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
        finally
        {
            if (hProcess != IntPtr.Zero)
            {
                CloseHandle(hProcess);
            }
        }
    }

    private static void TryClearProcessCpuSets(IntPtr hProcess)
    {
        try
        {
            SetProcessDefaultCpuSets(hProcess, null, 0);
        }
        catch
        {
            // 忽略不支持该 API 的旧版系统
        }
    }

    /// <summary>
    /// 设置进程所有线程的 CPU Sets 软亲和性
    /// </summary>
    public int SetThreadsCpuSets(int processId, IReadOnlyList<int> coreIndices)
    {
        int successCount = 0;
        var cpuSetIds = ResolveCpuSetIds(coreIndices);
        if (cpuSetIds.Length == 0) return 0;

        try
        {
            using var process = Process.GetProcessById(processId);
            foreach (ProcessThread thread in process.Threads)
            {
                IntPtr hThread = IntPtr.Zero;
                try
                {
                    hThread = OpenThread(THREAD_SET_LIMITED_INFORMATION | THREAD_SET_INFORMATION, false, thread.Id);
                    if (hThread != IntPtr.Zero && SetThreadSelectedCpuSets(hThread, cpuSetIds, (uint)cpuSetIds.Length))
                    {
                        successCount++;
                    }
                }
                catch
                {
                    // 忽略已退出或受保护线程
                }
                finally
                {
                    if (hThread != IntPtr.Zero)
                    {
                        CloseHandle(hThread);
                    }
                }
            }
        }
        catch
        {
            // 忽略进程已退出或权限不足
        }
        return successCount;
    }

    /// <summary>
    /// 设置进程优先级
    /// </summary>
    public bool SetProcessPriority(int processId, ProcessPriorityLevel priority)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.PriorityClass = priority switch
            {
                ProcessPriorityLevel.Idle => ProcessPriorityClass.Idle,
                ProcessPriorityLevel.BelowNormal => ProcessPriorityClass.BelowNormal,
                ProcessPriorityLevel.Normal => ProcessPriorityClass.Normal,
                ProcessPriorityLevel.AboveNormal => ProcessPriorityClass.AboveNormal,
                ProcessPriorityLevel.High => ProcessPriorityClass.High,
                ProcessPriorityLevel.RealTime => ProcessPriorityClass.RealTime,
                _ => ProcessPriorityClass.Normal
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 启用或禁用 Windows EcoQoS 效率模式（ProcessPowerThrottling）
    /// </summary>
    public bool SetProcessEcoQos(int processId, bool enable)
    {
        IntPtr hProcess = IntPtr.Zero;
        try
        {
            hProcess = OpenProcess(PROCESS_SET_INFORMATION, false, processId);
            if (hProcess == IntPtr.Zero) return false;

            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = enable ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u
            };

            return SetProcessInformation(
                hProcess,
                ProcessPowerThrottling,
                ref state,
                (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hProcess != IntPtr.Zero)
            {
                CloseHandle(hProcess);
            }
        }
    }

    /// <summary>
    /// 设置进程所有线程的硬亲和性
    /// </summary>
    public int SetThreadsAffinity(int processId, long affinityMask)
    {
        int successCount = 0;
        if (affinityMask == 0) return 0;

        try
        {
            using var process = Process.GetProcessById(processId);
            foreach (ProcessThread thread in process.Threads)
            {
                IntPtr hThread = IntPtr.Zero;
                try
                {
                    hThread = OpenThread(THREAD_SET_INFORMATION | THREAD_QUERY_INFORMATION, false, thread.Id);
                    if (hThread != IntPtr.Zero)
                    {
                        if (SetThreadAffinityMask(hThread, new UIntPtr(unchecked((ulong)affinityMask))) != UIntPtr.Zero)
                        {
                            successCount++;
                        }
                    }
                }
                catch
                {
                    // 忽略已退出线程
                }
                finally
                {
                    if (hThread != IntPtr.Zero)
                    {
                        CloseHandle(hThread);
                    }
                }
            }
        }
        catch
        {
            // 忽略进程访问失败
        }
        return successCount;
    }

    /// <summary>
    /// 将进程线程的首选核心（IdealProcessor）设置为指定核心，或按顺序轮流分散到多个候选核心
    /// </summary>
    public int SetThreadsIdealProcessors(int processId, IReadOnlyList<int> preferredCores, bool distributeAcrossCores = false)
    {
        int successCount = 0;
        if (preferredCores.Count == 0) return 0;

        try
        {
            using var process = Process.GetProcessById(processId);
            int idx = distributeAcrossCores ? _roundRobinIndex : 0;

            foreach (ProcessThread thread in process.Threads)
            {
                IntPtr hThread = IntPtr.Zero;
                try
                {
                    hThread = OpenThread(THREAD_SET_INFORMATION | THREAD_QUERY_INFORMATION, false, thread.Id);
                    if (hThread != IntPtr.Zero)
                    {
                        int targetCore = preferredCores[idx % preferredCores.Count];
                        var procNum = new PROCESSOR_NUMBER
                        {
                            Group = (ushort)(targetCore / 64),
                            Number = (byte)(targetCore % 64),
                            Reserved = 0
                        };

                        if (SetThreadIdealProcessorEx(hThread, ref procNum, out _))
                        {
                            successCount++;
                        }

                        if (distributeAcrossCores)
                        {
                            idx++;
                        }
                    }
                }
                catch
                {
                    // 忽略已退出线程
                }
                finally
                {
                    if (hThread != IntPtr.Zero)
                    {
                        CloseHandle(hThread);
                    }
                }
            }

            if (distributeAcrossCores)
            {
                _roundRobinIndex = idx % preferredCores.Count;
            }
        }
        catch
        {
            // 忽略进程访问失败
        }
        return successCount;
    }

    /// <summary>
    /// 根据选中的核心计算组 0 亲和性掩码
    /// </summary>
    public long CalculateAffinityMask(IEnumerable<CpuCore> selectedCores)
    {
        long mask = 0;
        foreach (var core in selectedCores.Where(c => c.IsSelected))
        {
            mask |= core.AffinityMask;
        }
        return mask;
    }

    /// <summary>
    /// 根据核心索引集合计算组 0 亲和性掩码
    /// </summary>
    public static long CalculateAffinityMaskFromIndices(IEnumerable<int> coreIndices)
    {
        long mask = 0;
        foreach (var idx in coreIndices)
        {
            if (idx is >= 0 and < 64)
            {
                mask |= 1L << idx;
            }
        }
        return mask;
    }

    /// <summary>
    /// 将 64 位掩码还原为逻辑核心索引列表
    /// </summary>
    public static List<int> ExtractCoreIndicesFromMask(long affinityMask)
    {
        var indices = new List<int>();
        ulong unsigned = unchecked((ulong)affinityMask);
        for (int i = 0; i < 64; i++)
        {
            if ((unsigned & (1UL << i)) != 0)
            {
                indices.Add(i);
            }
        }
        return indices;
    }

    /// <summary>
    /// 根据绑定模式对单个进程执行一次核心与调度策略应用
    /// </summary>
    public bool ApplyPolicyToProcess(
        int processId,
        IReadOnlyList<int> coreIndices,
        Models.BindingMode bindingMode,
        int? priorityCoreIndex,
        bool applyToThreads,
        IReadOnlyCollection<int>? efficiencyCoreIndices,
        float[]? coreUsages,
        out string? errorMessage,
        out string policySummary)
    {
        errorMessage = null;
        policySummary = string.Empty;

        if (coreIndices.Count == 0)
        {
            errorMessage = "未选择有效核心";
            return false;
        }

        // 计算本次策略实际生效的核心列表
        List<int> effectiveCores = bindingMode switch
        {
            Models.BindingMode.D2 when priorityCoreIndex.HasValue && !coreIndices.Contains(priorityCoreIndex.Value)
                => coreIndices.Append(priorityCoreIndex.Value).Distinct().OrderBy(i => i).ToList(),
            Models.BindingMode.D3PowerSave when efficiencyCoreIndices != null && efficiencyCoreIndices.Count > 0
                => ResolvePowerSaveCores(coreIndices, efficiencyCoreIndices),
            _ => coreIndices.Distinct().OrderBy(i => i).ToList()
        };

        long group0Mask = CalculateAffinityMaskFromIndices(effectiveCores);
        bool useSoftCpuSets = bindingMode is Models.BindingMode.Dynamic
            or Models.BindingMode.D3PowerSave
            or Models.BindingMode.LoadBalance;

        bool applied;
        if (useSoftCpuSets)
        {
            applied = SetProcessCpuSets(processId, effectiveCores, out errorMessage);
            if (!applied && group0Mask != 0 && errorMessage?.Contains("拒绝访问") != true)
            {
                // 系统不支持 CPU Sets 时回退到硬亲和性
                applied = SetProcessAffinity(processId, group0Mask, out errorMessage);
                useSoftCpuSets = false;
            }
        }
        else
        {
            applied = group0Mask != 0
                ? SetProcessAffinity(processId, group0Mask, out errorMessage)
                : SetProcessCpuSets(processId, effectiveCores, out errorMessage);
        }

        if (!applied)
        {
            return false;
        }

        // 应用子线程约束
        if (applyToThreads)
        {
            if (useSoftCpuSets)
            {
                SetThreadsCpuSets(processId, effectiveCores);
            }
            else if (group0Mask != 0)
            {
                SetThreadsAffinity(processId, group0Mask);
            }
        }

        // 依据模式设置 EcoQoS / IO 优先级 / IdealProcessor
        if (bindingMode == Models.BindingMode.D3PowerSave)
        {
            SetProcessEcoQos(processId, enable: true);
            SetProcessIoPriority(processId, IO_PRIORITY_LOW);
            policySummary = $"EcoQoS 省电 ({effectiveCores.Count} 核)";
        }
        else
        {
            SetProcessEcoQos(processId, enable: false);

            if (bindingMode == Models.BindingMode.RoundRobin)
            {
                SetThreadsIdealProcessors(processId, effectiveCores, distributeAcrossCores: true);
                policySummary = $"轮询分散 ({effectiveCores.Count} 核)";
            }
            else if (bindingMode == Models.BindingMode.LoadBalance)
            {
                var orderedByLoad = OrderCoresByUsage(effectiveCores, coreUsages);
                // 按负载由低到高将线程首选核分散到最空闲的一半核心（至少 1 个）
                int preferredSlice = Math.Max(1, (orderedByLoad.Count + 1) / 2);
                SetThreadsIdealProcessors(processId, orderedByLoad.Take(preferredSlice).ToList(), distributeAcrossCores: true);
                policySummary = $"负载均衡 (首选核心 {orderedByLoad[0]})";
            }
            else if (bindingMode == Models.BindingMode.D2 && priorityCoreIndex.HasValue)
            {
                SetThreadsIdealProcessors(processId, new[] { priorityCoreIndex.Value }, distributeAcrossCores: false);
                policySummary = $"D2 首选核心 {priorityCoreIndex.Value} ({effectiveCores.Count} 核)";
            }
            else
            {
                // Dynamic / Static 模式下，如果用户选择了位于选定核心池内的优先核心，则同步应用 IdealProcessor
                if (priorityCoreIndex.HasValue && effectiveCores.Contains(priorityCoreIndex.Value))
                {
                    SetThreadsIdealProcessors(processId, new[] { priorityCoreIndex.Value }, distributeAcrossCores: false);
                }
                policySummary = useSoftCpuSets
                    ? $"CPU Sets ({effectiveCores.Count} 核)"
                    : $"硬绑定 0x{group0Mask:X}";
            }
        }

        return true;
    }

    private static List<int> ResolvePowerSaveCores(IReadOnlyList<int> selectedCores, IReadOnlyCollection<int> efficiencyCores)
    {
        var intersection = selectedCores.Where(efficiencyCores.Contains).Distinct().OrderBy(i => i).ToList();
        return intersection.Count > 0 ? intersection : selectedCores.Distinct().OrderBy(i => i).ToList();
    }

    private static List<int> OrderCoresByUsage(List<int> cores, float[]? coreUsages)
    {
        if (coreUsages == null || coreUsages.Length == 0)
            return cores;

        return cores
            .OrderBy(c => c >= 0 && c < coreUsages.Length ? coreUsages[c] : 100f)
            .ThenBy(c => c)
            .ToList();
    }

    /// <summary>
    /// 开始监控并绑定单个目标进程（推荐：传入完整核心索引列表与能效核集合）
    /// </summary>
    public void StartMonitoring(
        string processName,
        IReadOnlyList<int> coreIndices,
        Models.BindingMode bindingMode,
        int? priorityCoreIndex,
        ProcessPriorityLevel priority,
        bool applyToThreads,
        int monitorInterval,
        IReadOnlyCollection<int>? efficiencyCoreIndices,
        Action<string> onStatusChanged,
        Action<bool> onProcessFound)
    {
        StopMonitoring();

        _monitorCts = new CancellationTokenSource();
        var token = _monitorCts.Token;

        Statistics.StartTime = DateTime.Now;
        Statistics.ApplyCount = 0;
        Statistics.ProcessDetectedCount = 0;

        // LoadBalance 启动前先取一次基线快照
        if (bindingMode == Models.BindingMode.LoadBalance)
        {
            SamplePerCoreUsage();
        }

        _monitorTask = Task.Run(async () =>
        {
            var boundProcessIds = new HashSet<int>();
            var processWithPrioritySet = new HashSet<int>();
            var reportedFailedPids = new HashSet<int>();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    var processes = _processService.FindProcessesByName(processName);

                    if (processes.Count > 0)
                    {
                        onProcessFound(true);

                        float[]? coreUsages = bindingMode == Models.BindingMode.LoadBalance
                            ? SamplePerCoreUsage()
                            : null;

                        foreach (var processInfo in processes)
                        {
                            bool isNewProcess = !boundProcessIds.Contains(processInfo.ProcessId);

                            if (isNewProcess)
                            {
                                Statistics.ProcessDetectedCount++;
                            }

                            bool shouldReapply = isNewProcess
                                || bindingMode is Models.BindingMode.Dynamic
                                    or Models.BindingMode.D2
                                    or Models.BindingMode.LoadBalance
                                    or Models.BindingMode.RoundRobin;

                            if (shouldReapply)
                            {
                                if (ApplyPolicyToProcess(
                                    processInfo.ProcessId,
                                    coreIndices,
                                    bindingMode,
                                    priorityCoreIndex,
                                    applyToThreads,
                                    efficiencyCoreIndices,
                                    coreUsages,
                                    out var affinityError,
                                    out var summary))
                                {
                                    reportedFailedPids.Remove(processInfo.ProcessId);
                                    if (isNewProcess)
                                    {
                                        boundProcessIds.Add(processInfo.ProcessId);
                                        Statistics.ApplyCount++;
                                        onStatusChanged($"已绑定 [{processInfo.ProcessId}] {summary}");
                                    }
                                }
                                else if (reportedFailedPids.Add(processInfo.ProcessId))
                                {
                                    onStatusChanged($"绑定 [{processInfo.ProcessId}] 失败: {affinityError}");
                                }
                            }

                            // 设置进程优先级（只设置一次）
                            if (!processWithPrioritySet.Contains(processInfo.ProcessId) && priority != ProcessPriorityLevel.Normal)
                            {
                                if (SetProcessPriority(processInfo.ProcessId, priority))
                                {
                                    processWithPrioritySet.Add(processInfo.ProcessId);
                                    onStatusChanged($"已设置优先级: {GetPriorityName(priority)}");
                                }
                            }
                        }
                    }
                    else
                    {
                        onProcessFound(false);
                        boundProcessIds.Clear();
                        processWithPrioritySet.Clear();
                        reportedFailedPids.Clear();
                    }

                    // 清理已退出的进程
                    boundProcessIds.RemoveWhere(pid => !_processService.IsProcessRunning(pid));
                    processWithPrioritySet.RemoveWhere(pid => !_processService.IsProcessRunning(pid));
                    reportedFailedPids.RemoveWhere(pid => !_processService.IsProcessRunning(pid));

                    int interval = bindingMode is Models.BindingMode.LoadBalance
                        ? Math.Max(1000, monitorInterval)
                        : Math.Max(500, monitorInterval);
                    await Task.Delay(interval, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    onStatusChanged($"错误: {ex.Message}");
                    await Task.Delay(5000, token);
                }
            }

            Statistics.TotalRunTime = DateTime.Now - Statistics.StartTime;
        }, token);
    }

    /// <summary>
    /// 开始监控并绑定进程（兼容掩码调用）
    /// </summary>
    public void StartMonitoring(
        string processName,
        long affinityMask,
        Models.BindingMode bindingMode,
        int? priorityCoreIndex,
        ProcessPriorityLevel priority,
        bool applyToThreads,
        int monitorInterval,
        Action<string> onStatusChanged,
        Action<bool> onProcessFound)
    {
        StartMonitoring(
            processName,
            ExtractCoreIndicesFromMask(affinityMask),
            bindingMode,
            priorityCoreIndex,
            priority,
            applyToThreads,
            monitorInterval,
            null,
            onStatusChanged,
            onProcessFound);
    }

    /// <summary>
    /// 简化版开始监控（向后兼容）
    /// </summary>
    public void StartMonitoring(
        string processName,
        long affinityMask,
        Models.BindingMode bindingMode,
        int? priorityCoreIndex,
        Action<string> onStatusChanged,
        Action<bool> onProcessFound)
    {
        StartMonitoring(processName, affinityMask, bindingMode, priorityCoreIndex,
            ProcessPriorityLevel.Normal, true, 1000, onStatusChanged, onProcessFound);
    }

    /// <summary>
    /// 停止单进程监控
    /// </summary>
    public void StopMonitoring()
    {
        var cts = _monitorCts;
        var task = _monitorTask;
        _monitorCts = null;
        _monitorTask = null;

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
            _roundRobinIndex = 0;
        }
    }

    /// <summary>
    /// 启动进程组的后台持续监控（支持新进程自动接入与退出清理）
    /// </summary>
    public void StartGroupMonitoring(
        string groupId,
        IReadOnlyList<string> processNames,
        IReadOnlyList<int> coreIndices,
        Models.BindingMode bindingMode,
        int? priorityCoreIndex,
        ProcessPriorityLevel priority,
        bool applyToThreads,
        int monitorInterval,
        IReadOnlyCollection<int>? efficiencyCoreIndices,
        Action<IReadOnlyList<ProcessInfo>> onProcessesUpdated,
        Action<string> onStatusChanged)
    {
        StopGroupMonitoring(groupId);

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var namesSnapshot = processNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var coresSnapshot = coreIndices.Distinct().OrderBy(i => i).ToList();

        if (bindingMode == Models.BindingMode.LoadBalance)
        {
            SamplePerCoreUsage();
        }

        var task = Task.Run(async () =>
        {
            var boundPids = new HashSet<int>();
            var prioritySetPids = new HashSet<int>();
            var failedPids = new HashSet<int>();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    var foundProcesses = new List<ProcessInfo>();
                    var seenPids = new HashSet<int>();

                    foreach (var name in namesSnapshot)
                    {
                        foreach (var proc in _processService.FindProcessesByName(name))
                        {
                            if (seenPids.Add(proc.ProcessId))
                            {
                                foundProcesses.Add(proc);
                            }
                        }
                    }

                    float[]? coreUsages = bindingMode == Models.BindingMode.LoadBalance && foundProcesses.Count > 0
                        ? SamplePerCoreUsage()
                        : null;

                    foreach (var proc in foundProcesses)
                    {
                        bool isNew = !boundPids.Contains(proc.ProcessId);
                        bool shouldReapply = isNew
                            || bindingMode is Models.BindingMode.Dynamic
                                or Models.BindingMode.D2
                                or Models.BindingMode.LoadBalance
                                or Models.BindingMode.RoundRobin;

                        if (shouldReapply)
                        {
                            if (ApplyPolicyToProcess(
                                proc.ProcessId,
                                coresSnapshot,
                                bindingMode,
                                priorityCoreIndex,
                                applyToThreads,
                                efficiencyCoreIndices,
                                coreUsages,
                                out var err,
                                out var summary))
                            {
                                failedPids.Remove(proc.ProcessId);
                                if (isNew)
                                {
                                    boundPids.Add(proc.ProcessId);
                                    onStatusChanged($"进程组已绑定 {proc.ProcessName}[{proc.ProcessId}] {summary}");
                                }
                            }
                            else if (failedPids.Add(proc.ProcessId))
                            {
                                onStatusChanged($"进程组绑定 {proc.ProcessName}[{proc.ProcessId}] 失败: {err}");
                            }
                        }

                        if (!prioritySetPids.Contains(proc.ProcessId) && priority != ProcessPriorityLevel.Normal)
                        {
                            if (SetProcessPriority(proc.ProcessId, priority))
                            {
                                prioritySetPids.Add(proc.ProcessId);
                            }
                        }
                    }

                    // 清理已退出进程状态
                    boundPids.RemoveWhere(pid => !seenPids.Contains(pid));
                    prioritySetPids.RemoveWhere(pid => !seenPids.Contains(pid));
                    failedPids.RemoveWhere(pid => !seenPids.Contains(pid));

                    onProcessesUpdated(foundProcesses);

                    await Task.Delay(Math.Max(1000, monitorInterval), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    onStatusChanged($"进程组监控异常: {ex.Message}");
                    await Task.Delay(3000, token);
                }
            }
        }, token);

        _groupMonitors[groupId] = (cts, task);
    }

    /// <summary>
    /// 停止指定进程组的后台监控
    /// </summary>
    public void StopGroupMonitoring(string groupId)
    {
        if (!_groupMonitors.TryRemove(groupId, out var entry))
            return;

        try
        {
            entry.Cts.Cancel();
            if (!entry.Task.IsCompleted)
            {
                entry.Task.Wait(TimeSpan.FromMilliseconds(500));
            }
        }
        catch
        {
            // 忽略取消异常
        }
        finally
        {
            entry.Cts.Dispose();
        }
    }

    /// <summary>
    /// 停止所有进程组的后台监控
    /// </summary>
    public void StopAllGroupMonitoring()
    {
        foreach (var groupId in _groupMonitors.Keys.ToList())
        {
            StopGroupMonitoring(groupId);
        }
    }

    private static string GetPriorityName(ProcessPriorityLevel priority)
    {
        return priority switch
        {
            ProcessPriorityLevel.Idle => "空闲",
            ProcessPriorityLevel.BelowNormal => "低于正常",
            ProcessPriorityLevel.Normal => "正常",
            ProcessPriorityLevel.AboveNormal => "高于正常",
            ProcessPriorityLevel.High => "高",
            ProcessPriorityLevel.RealTime => "实时",
            _ => "未知"
        };
    }

    /// <summary>
    /// 一次性应用亲和性设置
    /// </summary>
    public (int success, int failed) ApplyAffinityOnce(string processName, long affinityMask, bool applyToThreads = false)
    {
        int success = 0;
        int failed = 0;

        var processes = _processService.FindProcessesByName(processName);

        foreach (var process in processes)
        {
            if (SetProcessAffinity(process.ProcessId, affinityMask))
            {
                success++;
                if (applyToThreads)
                {
                    SetThreadsAffinity(process.ProcessId, affinityMask);
                }
            }
            else
            {
                failed++;
            }
        }

        return (success, failed);
    }

    /// <summary>
    /// 设置进程的 IO 优先级
    /// </summary>
    public bool SetProcessIoPriority(int processId, int ioPriority)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            int priority = ioPriority;
            int result = NtSetInformationProcess(process.Handle, ProcessIoPriority, ref priority, sizeof(int));
            return result == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 禁用进程的优先级提升（可以提高帧时间稳定性）
    /// </summary>
    public bool DisablePriorityBoost(int processId, bool disable = true)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return SetProcessPriorityBoost(process.Handle, disable);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 应用完整的游戏优化配置
    /// </summary>
    public GameOptimizeResult OptimizeForGaming(int processId, long affinityMask, bool applyToThreads = true)
    {
        var result = new GameOptimizeResult { ProcessId = processId };

        try
        {
            // 1. 设置 CPU 亲和性
            result.AffinitySet = SetProcessAffinity(processId, affinityMask, out var affinityErr);
            if (!result.AffinitySet && !string.IsNullOrEmpty(affinityErr))
            {
                result.ErrorMessage = affinityErr;
            }

            // 2. 设置线程亲和性
            if (applyToThreads && result.AffinitySet)
            {
                result.ThreadsAffected = SetThreadsAffinity(processId, affinityMask);
            }

            // 3. 设置高优先级
            result.PrioritySet = SetProcessPriority(processId, ProcessPriorityLevel.High);

            // 4. 设置高 IO 优先级
            result.IoPrioritySet = SetProcessIoPriority(processId, IO_PRIORITY_HIGH);

            // 5. 禁用优先级提升（提高稳定性）
            result.PriorityBoostDisabled = DisablePriorityBoost(processId, true);

            result.Success = result.AffinitySet && result.PrioritySet;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
        }

        return result;
    }

    /// <summary>
    /// 降低后台进程优先级（释放资源给游戏）
    /// </summary>
    public int ThrottleBackgroundProcesses(IEnumerable<string> excludeProcessNames)
    {
        int throttledCount = 0;
        var excludeSet = new HashSet<string>(excludeProcessNames, StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    // 跳过排除的进程
                    if (excludeSet.Contains(process.ProcessName))
                        continue;

                    // 跳过系统进程
                    if (process.SessionId == 0)
                        continue;

                    // 跳过已经是低优先级的进程
                    if (process.PriorityClass <= ProcessPriorityClass.BelowNormal)
                        continue;

                    // 降低优先级并启用 EcoQoS / 低 IO 优先级
                    process.PriorityClass = ProcessPriorityClass.BelowNormal;
                    SetProcessIoPriority(process.Id, IO_PRIORITY_LOW);
                    SetProcessEcoQos(process.Id, enable: true);

                    throttledCount++;
                }
                catch
                {
                    // 忽略无权限的进程
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
            // 忽略错误
        }

        return throttledCount;
    }
}

/// <summary>
/// 游戏优化结果
/// </summary>
public class GameOptimizeResult
{
    public int ProcessId { get; set; }
    public bool Success { get; set; }
    public bool AffinitySet { get; set; }
    public int ThreadsAffected { get; set; }
    public bool PrioritySet { get; set; }
    public bool IoPrioritySet { get; set; }
    public bool PriorityBoostDisabled { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;

    public string Summary => Success
        ? $"优化成功: 亲和性={AffinitySet}, 线程={ThreadsAffected}, 优先级={PrioritySet}"
        : $"优化失败: {ErrorMessage}";
}
