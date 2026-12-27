using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Shell;
using WTT_BundleMaster.Services;

namespace WTT_BundleMaster;

public partial class MainWindow
{
    private readonly ConfigurationService _configService = new ConfigurationService();

    public MainWindow()
    {
        InitializeComponent();
        Browser.BlazorWebViewInitialized += (_, args) =>
            args.WebView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(16, 18, 23);

        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        StateChanged += (_, _) => UpdateCaption();
        DpiChanged += (_, _) => UpdateCaption();
        InitializeServices();
        ApplyTheme();
        _configService.OnConfigUpdated += ApplyTheme;
        Closed += (_, _) => _configService.OnConfigUpdated -= ApplyTheme;
    }

    private void ApplyTheme()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(ApplyTheme);
            return;
        }

        var dark = _configService.Config.DarkMode;
        if (dark == _dark) return;
        _dark = dark;
        Resources["ChromeBackground"] = Brush(dark ? "#15181E" : "#F6F8FA");
        Resources["ChromeText"] = Brush(dark ? "#F3F6FA" : "#172029");
        Resources["ChromeAccent"] = Brush(dark ? "#60E4B4" : "#006947");
        Resources["ChromeEdge"] = Brush(dark ? "#30353F" : "#D3DAE1");
    }

    private bool? _dark;
    private static SolidColorBrush Brush(string value) => new((Color)ColorConverter.ConvertFromString(value));

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private Thickness MaximizedInset()
    {
        // Windows extends a maximized frame past the work area by both
        // the resize border and the invisible window padding.
        const int sizeFrame = 32, paddedBorder = 92;
        var scale = VisualTreeHelper.GetDpi(this);
        var dpi = (uint)Math.Round(scale.PixelsPerInchX);
        var pixels = GetSystemMetricsForDpi(sizeFrame, dpi) + GetSystemMetricsForDpi(paddedBorder, dpi);
        return new Thickness(pixels / scale.DpiScaleX);
    }

    private void UpdateCaption()
    {
        var expanded = WindowState == WindowState.Maximized;
        Frame.Margin = expanded ? MaximizedInset() : new Thickness(0);
        Zoom.Content = expanded ? "\uE923" : "\uE922";
        Zoom.ToolTip = expanded ? "Restore" : "Maximize";
        AutomationProperties.SetName(Zoom, (string)Zoom.ToolTip);
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void CloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void ToggleMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void InitializeServices()
    {
        var serviceCollection = new ServiceCollection();
        var syncContext = new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher);
        serviceCollection.AddSingleton<SynchronizationContext>(syncContext);

        _configService.Initialize();
        serviceCollection.AddWpfBlazorWebView();
        serviceCollection.AddBlazorWebViewDeveloperTools();
        serviceCollection.AddSingleton<LogService>();
        serviceCollection.AddSingleton<IFileDialogService, WpfFileDialogService>();
        serviceCollection.AddScoped<RemapperService>();
        serviceCollection.AddSingleton<ReplacerService>();
        serviceCollection.AddScoped<FileSearcherService>();

        serviceCollection.AddSingleton(_configService);

        var serviceProvider = serviceCollection.BuildServiceProvider();
        Resources["services"] = serviceProvider;

        var replacer = serviceProvider.GetRequiredService<ReplacerService>();
        TaskbarItemInfo = new TaskbarItemInfo();
        replacer.ProgressChanged += UpdateTaskbar;
        Closed += (_, _) => replacer.ProgressChanged -= UpdateTaskbar;
    }

    private void UpdateTaskbar(BundleProgress progress)
    {
        Dispatcher.InvokeAsync(() =>
        {
            TaskbarItemInfo.ProgressState = progress.Stage switch
            {
                BundleStage.Scanning or BundleStage.Indexing or BundleStage.Checking => TaskbarItemProgressState.Indeterminate,
                BundleStage.Processing => TaskbarItemProgressState.Normal,
                _ => TaskbarItemProgressState.None
            };
            TaskbarItemInfo.ProgressValue = progress.Total > 0 ? (double)progress.Completed / progress.Total : 0;
        });
    }
}
