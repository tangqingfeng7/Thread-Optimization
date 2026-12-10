using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ThreadOptimization.Models;
using ThreadOptimization.Services;

namespace ThreadOptimization.Views;

/// <summary>
/// 进程选择器窗口（异步提取并展示各程序真实原图标）
/// </summary>
public partial class ProcessSelectorWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_MAINWINDOW = 2;

    private readonly ProcessService _processService;
    private List<ProcessInfo> _allProcesses = new();
    private int _loadGeneration;

    /// <summary>
    /// 选中的进程名
    /// </summary>
    public string? SelectedProcessName { get; private set; }

    /// <summary>
    /// 选中程序的真实图标
    /// </summary>
    public ImageSource? SelectedProcessIcon { get; private set; }

    public ProcessSelectorWindow()
    {
        InitializeComponent();
        _processService = new ProcessService();

        SourceInitialized += (_, _) => ApplyNativeWindowEffects();
        Loaded += async (_, _) =>
        {
            SearchBox.Focus();
            await LoadProcessesAsync();
        };
        Closed += (_, _) =>
        {
            // 关闭选择器后立即解除进程与图标强引用，避免后台常驻占用内存
            ProcessList.ItemsSource = null;
            _allProcesses.Clear();
            _allProcesses.TrimExcess();
            ProcessService.TrimIconCache();
        };
    }

    private void ApplyNativeWindowEffects()
    {
        bool backdropEnabled = false;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int dark = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

                int round = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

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
            DialogRoot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x14, 0x14, 0x17));
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1 && e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter && ProcessList.SelectedItem != null)
        {
            SelectProcess();
        }
    }

    private async Task LoadProcessesAsync()
    {
        int currentGen = ++_loadGeneration;
        bool includeBackground = ShowAllCheckBox?.IsChecked == true;

        LoadingPanel.Visibility = Visibility.Visible;
        ProcessList.Visibility = Visibility.Collapsed;

        var processes = await _processService.GetAllProcessesWithIconsAsync(includeBackground);
        if (currentGen != _loadGeneration) return;

        _allProcesses = processes;
        ApplyFilter();

        LoadingPanel.Visibility = Visibility.Collapsed;
        ProcessList.Visibility = Visibility.Visible;
    }

    private void ApplyFilter()
    {
        var searchText = SearchBox?.Text.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(searchText))
        {
            ProcessList.ItemsSource = _allProcesses;
        }
        else
        {
            ProcessList.ItemsSource = _allProcesses
                .Where(p => p.ProcessName.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                            p.WindowTitle.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ApplyFilter();
    }

    private async void ShowAllCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            await LoadProcessesAsync();
        }
    }

    private void ProcessList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        SelectProcess();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        await LoadProcessesAsync();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void SelectButton_Click(object sender, RoutedEventArgs e)
    {
        SelectProcess();
    }

    private void SelectProcess()
    {
        if (ProcessList.SelectedItem is ProcessInfo process)
        {
            SelectedProcessName = process.ProcessName;
            SelectedProcessIcon = process.AppIcon;
            DialogResult = true;
            Close();
        }
    }
}
