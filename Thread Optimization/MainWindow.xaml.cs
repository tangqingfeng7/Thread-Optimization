using System.ComponentModel;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using ThreadOptimization.Services;
using ThreadOptimization.ViewModels;

namespace ThreadOptimization;

/// <summary>
/// MainWindow.xaml 的交互逻辑
/// </summary>
public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint dwFlags);

    private static int _isTrimmingMemory;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_MAINWINDOW = 2;

    private TrayService? _trayService;
    private MainViewModel? _viewModel;
    private bool _isClosing;
    private bool _isCleanedUp;
    private bool _dontAskAgain;
    private bool _closeToTray = true; // 默认最小化到托盘

    public MainWindow()
    {
        InitializeComponent();
        InitializeViewModelBindings();
        InitializeTray();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        ApplyNativeWindowEffects();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 启动时柔和淡入主界面
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        RootLayout.BeginAnimation(OpacityProperty, fadeIn);

        // 启动淡入完成后裁剪一次一次性初始化（XAML/JIT/拓扑检测）遗留的冷工作集页面
        ScheduleMemoryTrim(1800);
    }

    /// <summary>
    /// 在后台安全压缩托管堆并将未使用的工作集页面归还操作系统（避免重入）
    /// </summary>
    private static void ScheduleMemoryTrim(int delayMs)
    {
        if (Interlocked.CompareExchange(ref _isTrimmingMemory, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);

                ProcessService.TrimIconCache();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

                SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
            }
            catch
            {
                // 裁剪失败不影响主流程
            }
            finally
            {
                Interlocked.Exchange(ref _isTrimmingMemory, 0);
            }
        });
    }

    /// <summary>
    /// 为窗口启用系统暗色边框、原生圆角与云母通透背景（不支持的旧系统自动回落为纯色炭黑）
    /// </summary>
    private void ApplyNativeWindowEffects()
    {
        bool backdropEnabled = false;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int darkMode = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                int roundCorners = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref roundCorners, sizeof(int));

                int mica = DWMSBT_MAINWINDOW;
                backdropEnabled = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref mica, sizeof(int)) == 0;
            }
        }
        catch
        {
            backdropEnabled = false;
        }

        if (!backdropEnabled)
        {
            RootLayout.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x11, 0x11, 0x13));
        }
    }

    private void InitializeViewModelBindings()
    {
        if (DataContext is MainViewModel viewModel)
        {
            _viewModel = viewModel;
            _dontAskAgain = viewModel.DontAskOnClose;
            _closeToTray = viewModel.MinimizeToTray;
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel == null) return;

        if (e.PropertyName is nameof(MainViewModel.IsRunning) or nameof(MainViewModel.TargetProcessName))
        {
            _trayService?.UpdateStatus(_viewModel.IsRunning, _viewModel.TargetProcessName);
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedTabIndex))
        {
            PlayPageTransitionAnimation();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsAdvancedExpanded))
        {
            AnimateAdvancedDrawer(_viewModel.IsAdvancedExpanded);
        }
    }

    /// <summary>
    /// 导航页签切换时的平滑淡入与上滑过渡动画
    /// </summary>
    private void PlayPageTransitionAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
        var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };

        PageHost.BeginAnimation(OpacityProperty, fade);
        PageSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
    }

    /// <summary>
    /// 高级核心调校面板的箭头旋转与展开过渡动画
    /// </summary>
    private void AnimateAdvancedDrawer(bool expanded)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var rotate = new DoubleAnimation(expanded ? 180 : 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
        AdvancedChevronRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, rotate);

        if (expanded)
        {
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
            var slide = new DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
            AdvancedContentPanel.BeginAnimation(OpacityProperty, fade);
            AdvancedSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
        }
        else if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void InitializeTray()
    {
        _trayService = new TrayService(this);
        _trayService.Initialize();
        if (_viewModel != null)
        {
            _trayService.UpdateStatus(_viewModel.IsRunning, _viewModel.TargetProcessName);
        }

        _trayService.OnShowWindow += () =>
        {
            Dispatcher.BeginInvoke(RestoreAndActivate);
        };

        _trayService.OnExitApp += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _isClosing = true;
                Close();
            });
        };

        _trayService.OnToggleMonitoring += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _viewModel?.ToggleMonitoring();
            });
        };
    }

    /// <summary>
    /// 从托盘或最小化状态恢复并置顶激活主窗口（供托盘双击与二次启动唤醒共用）
    /// </summary>
    public void RestoreAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Topmost = true;
        Topmost = false;
        Activate();
        _viewModel?.SetWindowVisibility(true);
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            // 无边框窗口最大化时限制在工作区内并补偿边距，防止遮挡任务栏或贴边裁切
            MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
            MaxWidth = SystemParameters.MaximizedPrimaryScreenWidth;
            RootLayout.Margin = new Thickness(7);
        }
        else
        {
            MaxHeight = double.PositiveInfinity;
            MaxWidth = double.PositiveInfinity;
            RootLayout.Margin = new Thickness(0);
        }

        if (WindowState == WindowState.Minimized)
        {
            _viewModel?.SetWindowVisibility(false);
            Hide();
            _trayService?.ShowBalloonTip("Thread Optimization", "程序已最小化到系统托盘，双击图标可恢复窗口");
            // 隐藏到托盘后待窗口与通知稳定再裁剪闲置页面，保持极低常驻内存
            ScheduleMemoryTrim(800);
        }
        else
        {
            _viewModel?.SetWindowVisibility(true);
        }
    }

    private void PerformExitCleanup()
    {
        if (_isCleanedUp) return;
        _isCleanedUp = true;

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel.Cleanup();
        }
        _trayService?.Dispose();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_isClosing)
        {
            PerformExitCleanup();
            return;
        }

        // 如果不再询问，直接执行上次的选择
        if (_dontAskAgain)
        {
            if (_closeToTray)
            {
                e.Cancel = true;
                WindowState = WindowState.Minimized;
            }
            else
            {
                _isClosing = true;
                PerformExitCleanup();
            }
            return;
        }

        // 取消关闭，延迟显示确认对话框
        e.Cancel = true;

        // 使用 Dispatcher 延迟调用，避免在 Closing 事件中显示对话框的问题
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ShowCloseDialog();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ShowCloseDialog()
    {
        var dialog = new CloseConfirmDialog();

        // 确保窗口可见且状态正常后再设置 Owner
        if (IsLoaded && IsVisible)
        {
            dialog.Owner = this;
        }

        if (dialog.ShowDialog() == true)
        {
            _dontAskAgain = dialog.DontAskAgain;
            _closeToTray = dialog.MinimizeToTray;
            _viewModel?.SaveCloseBehavior(_dontAskAgain, _closeToTray);

            if (dialog.MinimizeToTray)
            {
                WindowState = WindowState.Minimized;
            }
            else
            {
                _isClosing = true;
                Close();
            }
        }
    }
}
