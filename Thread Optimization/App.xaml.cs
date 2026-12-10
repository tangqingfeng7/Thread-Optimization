using System.IO;
using System.Threading;
using System.Windows;

// 明确指定使用 WPF 的类型，避免与 WinForms 冲突
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace ThreadOptimization;

/// <summary>
/// App.xaml 的交互逻辑
/// </summary>
public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\ThreadOptimization_SingleInstance_Mutex";
    private const string ActivateEventName = "Local\\ThreadOptimization_ActivateEvent";
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitRegistration;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out _ownsMutex);
        if (!_ownsMutex)
        {
            // 已有实例运行时直接通知它唤醒并切到前台，不再弹无意义的阻塞提示框
            if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var existingEvent))
            {
                using (existingEvent)
                {
                    existingEvent.Set();
                }
            }
            else
            {
                MessageBox.Show("Thread Optimization 已在运行，请检查系统托盘图标。", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }

        // 注册零开销事件监听：二次启动时自动恢复托盘里的主窗口
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (MainWindow is MainWindow mainWin)
                {
                    mainWin.RestoreAndActivate();
                }
            }),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        // 记录并处理各线程未捕获异常
        DispatcherUnhandledException += (s, args) =>
        {
            LogException("UI 线程异常", args.Exception);
            MessageBox.Show($"发生错误：{args.Exception.Message}", "错误",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                LogException("非托管/后台线程未处理异常", ex);
            }
        };

        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            LogException("异步任务未观察异常", args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateWaitRegistration?.Unregister(null);
        _activateWaitRegistration = null;
        _activateEvent?.Dispose();
        _activateEvent = null;

        if (_ownsMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
            _ownsMutex = false;
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        base.OnExit(e);
    }

    private static void LogException(string source, Exception ex)
    {
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ThreadOptimization");
            Directory.CreateDirectory(logDir);

            var logPath = Path.Combine(logDir, "error.log");
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            // 日志写入失败时忽略，避免二次崩溃
        }
    }
}
