using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DiscordGifCompressor;

public sealed class GifJobItem : INotifyPropertyChanged
{
    private string _statusText = "Waiting in queue...";
    private string _detailsText = "";
    private string _statusBadgeText = "QUEUED";
    private string _savingsBadgeText = "";
    private Visibility _showSavingsBadge = Visibility.Collapsed;
    private Brush _statusBrush = new SolidColorBrush(Color.FromRgb(136, 152, 176));
    private Brush _barBrush = new SolidColorBrush(Color.FromRgb(88, 101, 242));
    private Brush _cardBorderBrush = new SolidColorBrush(Color.FromRgb(38, 51, 73));
    private Brush _badgeBgBrush = new SolidColorBrush(Color.FromRgb(27, 39, 61));
    private Brush _badgeFgBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));
    private Visibility _showOpenButton = Visibility.Collapsed;
    private Visibility _showCancelButton = Visibility.Collapsed;
    private string _progressStateTag = "Idle";
    private double _progressValue;
    private double _animatedProgressValue;
    private string _etaText = "";
    private string _progressPercentText = "0%";
    private string _outputPath = "";

    public required string InputPath { get; init; }
    public required string FileName { get; init; }
    public CancellationTokenSource? Cts { get; set; }

    public string OutputPath
    {
        get => _outputPath;
        set { _outputPath = value; OnPropertyChanged(); }
    }

    public double ProgressValue
    {
        get => _progressValue;
        set
        {
            _progressValue = Math.Clamp(value, 0, 100);
            OnPropertyChanged();
            UpdateProgressLabel();
        }
    }

    public double AnimatedProgressValue
    {
        get => _animatedProgressValue;
        set { _animatedProgressValue = Math.Clamp(value, 0, 100); OnPropertyChanged(); }
    }

    public string EtaText
    {
        get => _etaText;
        set
        {
            _etaText = value;
            OnPropertyChanged();
            UpdateProgressLabel();
        }
    }

    public string ProgressStateTag
    {
        get => _progressStateTag;
        set { _progressStateTag = value; OnPropertyChanged(); }
    }

    public string StatusBadgeText
    {
        get => _statusBadgeText;
        set { _statusBadgeText = value; OnPropertyChanged(); }
    }

    public string SavingsBadgeText
    {
        get => _savingsBadgeText;
        set { _savingsBadgeText = value; OnPropertyChanged(); }
    }

    public Visibility ShowSavingsBadge
    {
        get => _showSavingsBadge;
        set { _showSavingsBadge = value; OnPropertyChanged(); }
    }

    public Brush BadgeBgBrush
    {
        get => _badgeBgBrush;
        set { _badgeBgBrush = value; OnPropertyChanged(); }
    }

    public Brush BadgeFgBrush
    {
        get => _badgeFgBrush;
        set { _badgeFgBrush = value; OnPropertyChanged(); }
    }

    public Brush CardBorderBrush
    {
        get => _cardBorderBrush;
        set { _cardBorderBrush = value; OnPropertyChanged(); }
    }

    public string ProgressPercentText
    {
        get => _progressPercentText;
        private set { _progressPercentText = value; OnPropertyChanged(); }
    }

    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); }
    }

    public string DetailsText
    {
        get => _detailsText;
        set { _detailsText = value; OnPropertyChanged(); }
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        set { _statusBrush = value; OnPropertyChanged(); }
    }

    public Brush BarBrush
    {
        get => _barBrush;
        set { _barBrush = value; OnPropertyChanged(); }
    }

    public Visibility ShowOpenButton
    {
        get => _showOpenButton;
        set { _showOpenButton = value; OnPropertyChanged(); }
    }

    public Visibility ShowCancelButton
    {
        get => _showCancelButton;
        set { _showCancelButton = value; OnPropertyChanged(); }
    }

    private void UpdateProgressLabel()
    {
        string pct = $"{(int)Math.Round(_progressValue)}%";
        ProgressPercentText = string.IsNullOrEmpty(_etaText) ? pct : $"{pct} • {_etaText}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private sealed record OptionItem<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private readonly ObservableCollection<GifJobItem> _items = [];
    private readonly Queue<(GifJobItem Item, CompressionOptions Options)> _queue = [];
    private readonly string[] _startupArgs;
    private bool _isProcessing;
    private bool _cancelBatchRequested;

    private static readonly Brush AccentBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
    private static readonly Brush AccentSoftBrush = new SolidColorBrush(Color.FromRgb(18, 48, 38));
    private static readonly Brush AccentBorderBrush = new SolidColorBrush(Color.FromRgb(31, 111, 74));
    private static readonly Brush InfoBrush = new SolidColorBrush(Color.FromRgb(129, 140, 248));
    private static readonly Brush BlurpleSoftBrush = new SolidColorBrush(Color.FromRgb(28, 33, 66));
    private static readonly Brush BlurpleBorderBrush = new SolidColorBrush(Color.FromRgb(62, 73, 158));
    private static readonly Brush WarningBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
    private static readonly Brush WarningSoftBrush = new SolidColorBrush(Color.FromRgb(47, 35, 16));
    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
    private static readonly Brush ErrorSoftBrush = new SolidColorBrush(Color.FromRgb(48, 21, 26));
    private static readonly Brush DefaultBorderBrush = new SolidColorBrush(Color.FromRgb(55, 73, 102));
    private static readonly Brush DefaultCardBrush = new SolidColorBrush(Color.FromRgb(20, 30, 48));
    private static readonly Brush DragActiveCardBrush = new SolidColorBrush(Color.FromRgb(16, 42, 34));
    private static readonly Brush SubtleBorderBrush = new SolidColorBrush(Color.FromRgb(38, 51, 73));

    private static readonly LinearGradientBrush ActiveGradient = new(
        [
            new GradientStop(Color.FromRgb(88, 101, 242), 0.0),
            new GradientStop(Color.FromRgb(56, 189, 248), 0.52),
            new GradientStop(Color.FromRgb(34, 197, 94), 1.0)
        ],
        new Point(0, 0), new Point(1, 0));

    private static readonly LinearGradientBrush DoneGradient = new(
        [
            new GradientStop(Color.FromRgb(22, 163, 74), 0.0),
            new GradientStop(Color.FromRgb(34, 197, 94), 1.0)
        ],
        new Point(0, 0), new Point(1, 0));

    public MainWindow(string[] startupArgs)
    {
        _startupArgs = startupArgs;
        InitializeComponent();

        ItemsList.ItemsSource = _items;

        PresetCombo.ItemsSource = GifCompressor.Presets;
        PresetCombo.DisplayMemberPath = nameof(PresetConfig.DisplayName);
        PresetCombo.SelectedIndex = 0;

        SpeedCombo.ItemsSource = new[]
        {
            new OptionItem<double>("1x (Normal)", 1.0),
            new OptionItem<double>("0.5x (Slow)", 0.5),
            new OptionItem<double>("1.25x", 1.25),
            new OptionItem<double>("1.5x", 1.5),
            new OptionItem<double>("2x (Fast)", 2.0)
        };
        SpeedCombo.SelectedIndex = 0;

        FpsCombo.ItemsSource = new[]
        {
            new OptionItem<int>("Original", 0),
            new OptionItem<int>("30 FPS", 30),
            new OptionItem<int>("20 FPS", 20),
            new OptionItem<int>("15 FPS", 15),
            new OptionItem<int>("10 FPS", 10)
        };
        FpsCombo.SelectedIndex = 0;

        EffectCombo.ItemsSource = new[]
        {
            new OptionItem<GifLoopEffect>("Normal", GifLoopEffect.Normal),
            new OptionItem<GifLoopEffect>("Reverse", GifLoopEffect.Reverse),
            new OptionItem<GifLoopEffect>("Boomerang", GifLoopEffect.Boomerang)
        };
        EffectCombo.SelectedIndex = 0;

        EngineCombo.ItemsSource = new[]
        {
            new OptionItem<GifEngineMode>("Auto (Gifsicle Fast)", GifEngineMode.AutoFast),
            new OptionItem<GifEngineMode>("Gifsicle Only", GifEngineMode.GifsicleOnly),
            new OptionItem<GifEngineMode>("ImageMagick Only", GifEngineMode.MagickOnly)
        };
        EngineCombo.SelectedIndex = 0;

        Loaded += MainWindow_Loaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        EnableDarkTitleBar();
    }

    private void EnableDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int enabled = 1;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref enabled, sizeof(int));
            }
        }
        catch
        {
            // Older OS fallback
        }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_startupArgs.Length > 0)
        {
            EnqueuePaths(_startupArgs);
        }
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PresetCombo.SelectedItem is PresetConfig cfg)
        {
            double mb = cfg.TargetBytes / (1024.0 * 1024.0);
            if (TargetMbBox != null)
            {
                TargetMbBox.Text = mb.ToString("0.##", CultureInfo.InvariantCulture);
            }
            if (FooterStatus != null && !_isProcessing)
            {
                FooterStatus.Text = $"Ready • Target under {cfg.LimitLabel}" + (cfg.MaxDimension > 0 ? $" (max {cfg.MaxDimension}px)" : "");
            }
        }
    }

    private CompressionOptions BuildCurrentOptions()
    {
        var preset = PresetCombo.SelectedItem as PresetConfig ?? GifCompressor.Presets[0];
        long targetBytes = preset.TargetBytes;
        string limitLabel = preset.LimitLabel;

        if (double.TryParse(TargetMbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double customMb) && customMb > 0.05)
        {
            double effectiveMb = Math.Abs(customMb - Math.Round(customMb)) < 0.001 && customMb >= 5
                ? customMb - 0.15
                : customMb;
            targetBytes = (long)(effectiveMb * 1024 * 1024);
            limitLabel = $"{customMb:0.##} MB";
        }

        double speed = (SpeedCombo.SelectedItem as OptionItem<double>)?.Value ?? 1.0;
        int maxFps = (FpsCombo.SelectedItem as OptionItem<int>)?.Value ?? 0;
        GifLoopEffect effect = (EffectCombo.SelectedItem as OptionItem<GifLoopEffect>)?.Value ?? GifLoopEffect.Normal;
        GifEngineMode engine = (EngineCombo.SelectedItem as OptionItem<GifEngineMode>)?.Value ?? GifEngineMode.AutoFast;
        bool stripMeta = StripMetadataCheck.IsChecked == true;

        return new CompressionOptions(targetBytes, preset.MaxDimension, limitLabel, speed, maxFps, effect, stripMeta, engine);
    }

    private void Window_PreviewDragEnter(object sender, DragEventArgs e) => HandleDragVisual(e, true);
    private void Window_PreviewDragOver(object sender, DragEventArgs e) => HandleDragVisual(e, true);

    private void Window_PreviewDragLeave(object sender, DragEventArgs e)
    {
        DropZone.BorderBrush = DefaultBorderBrush;
        DropZone.Background = DefaultCardBrush;
    }

    private void HandleDragVisual(DragEventArgs e, bool active)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            if (active)
            {
                DropZone.BorderBrush = AccentBrush;
                DropZone.Background = DragActiveCardBrush;
            }
        }
        else
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DropZone.BorderBrush = DefaultBorderBrush;
        DropZone.Background = DefaultCardBrush;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            EnqueuePaths(paths);
        }
    }

    private void DropZone_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && fe.TemplatedParent is Button)
            return;
        BrowseFiles();
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        BrowseFiles();
    }

    private void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var dialog = new OpenFolderDialog
        {
            Title = "Select folder containing GIF files"
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            EnqueuePaths([dialog.FolderName]);
        }
    }

    private void BrowseFiles()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select GIF files for Discord",
            Filter = "GIF Files (*.gif)|*.gif|All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            EnqueuePaths(dialog.FileNames);
        }
    }

    private void EnqueuePaths(IEnumerable<string> rawPaths)
    {
        var gifFiles = new List<string>();
        foreach (string path in rawPaths)
        {
            if (Directory.Exists(path))
            {
                gifFiles.AddRange(Directory.EnumerateFiles(path, "*.gif", SearchOption.AllDirectories));
            }
            else if (File.Exists(path) && path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            {
                gifFiles.Add(path);
            }
        }

        if (gifFiles.Count == 0)
        {
            FooterStatus.Text = "No .gif files found in selection.";
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        var options = BuildCurrentOptions();

        foreach (string gif in gifFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var job = new GifJobItem
            {
                InputPath = gif,
                FileName = Path.GetFileName(gif),
                DetailsText = $"Original: {GifCompressor.FormatBytes(new FileInfo(gif).Length)}"
            };
            _items.Insert(0, job);
            _queue.Enqueue((job, options));
        }

        if (!_isProcessing)
        {
            _ = ProcessQueueAsync();
        }
    }

    private async Task ProcessQueueAsync()
    {
        _isProcessing = true;
        _cancelBatchRequested = false;
        int totalBatch = _queue.Count;
        int completedCount = 0;

        CancelAllBtn.Visibility = Visibility.Visible;
        ClearListBtn.IsEnabled = false;
        OverallProgressBar.Visibility = Visibility.Visible;
        OverallProgressBar.Foreground = ActiveGradient;
        OverallProgressBar.Tag = "Active";
        OverallProgressBar.Value = 0;
        OverallPercentText.Foreground = InfoBrush;
        OverallPercentText.Text = "0%";

        GifJobItem? activeItem = null;
        double? activeEtaRemaining = null;
        bool activeCalibrating = true;

        // Lightweight visual easing timer (NEVER fabricates fake progress ahead of real engine reports)
        var easeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        easeTimer.Tick += (_, _) =>
        {
            if (activeItem == null) return;

            double diff = activeItem.ProgressValue - activeItem.AnimatedProgressValue;
            if (Math.Abs(diff) < 0.08)
                activeItem.AnimatedProgressValue = activeItem.ProgressValue;
            else
                activeItem.AnimatedProgressValue += diff * 0.25;

            double overall = ((completedCount + activeItem.AnimatedProgressValue / 100.0) / Math.Max(1, totalBatch)) * 100.0;
            overall = Math.Clamp(overall, 0, 100);
            OverallProgressBar.Value = overall;

            if (!activeCalibrating && activeEtaRemaining.HasValue && activeEtaRemaining.Value >= 0.4 && overall < 99.5)
            {
                int remainingJobs = Math.Max(0, _queue.Count);
                // Rough remaining time across batch uses active job ETA (accurate) + average if queued
                string etaSuffix = remainingJobs == 0
                    ? $"ETA {FormatEta(activeEtaRemaining.Value)}"
                    : $"item ETA {FormatEta(activeEtaRemaining.Value)}";
                OverallPercentText.Text = $"{(int)Math.Round(overall)}% • {etaSuffix}";
            }
            else
            {
                OverallPercentText.Text = $"{(int)Math.Round(overall)}%";
            }
        };
        easeTimer.Start();

        try
        {
            while (_queue.Count > 0)
            {
                totalBatch = Math.Max(totalBatch, completedCount + _queue.Count + 1);
                var (item, options) = _queue.Dequeue();

                if (_cancelBatchRequested)
                {
                    MarkCancelled(item);
                    completedCount++;
                    continue;
                }

                activeItem = item;
                activeEtaRemaining = null;
                activeCalibrating = true;

                item.Cts = new CancellationTokenSource();
                item.StatusBadgeText = "RUNNING";
                item.BadgeBgBrush = BlurpleSoftBrush;
                item.BadgeFgBrush = InfoBrush;
                item.CardBorderBrush = BlurpleBorderBrush;
                item.StatusBrush = InfoBrush;
                item.BarBrush = ActiveGradient;
                item.ProgressStateTag = "Active";
                item.ShowCancelButton = Visibility.Visible;
                item.EtaText = "Measuring...";
                FooterStatus.Text = $"Compressing {item.FileName} ({completedCount + 1}/{totalBatch})...";

                var progress = new Progress<CompressionProgress>(p =>
                {
                    item.StatusText = p.Message;
                    if (!string.IsNullOrEmpty(p.StageLabel))
                        item.StatusBadgeText = p.StageLabel.ToUpperInvariant();

                    if (p.Percent > item.ProgressValue || p.Percent >= 100)
                        item.ProgressValue = p.Percent;

                    activeCalibrating = p.IsCalibrating;
                    activeEtaRemaining = p.EstimatedRemainingSeconds;

                    if (p.Percent >= 99.5)
                        item.EtaText = "";
                    else if (p.IsCalibrating)
                        item.EtaText = "Measuring...";
                    else if (p.EstimatedRemainingSeconds.HasValue && p.EstimatedRemainingSeconds.Value >= 0.4)
                        item.EtaText = $"ETA {FormatEta(p.EstimatedRemainingSeconds.Value)}";
                    else
                        item.EtaText = "";
                });

                var result = await GifCompressor.CompressAsync(item.InputPath, options, progress, item.Cts.Token);
                item.Cts.Dispose();
                item.Cts = null;
                item.ShowCancelButton = Visibility.Collapsed;
                item.ProgressStateTag = "Idle";
                completedCount++;
                activeItem = null;
                activeEtaRemaining = null;

                item.EtaText = "";
                item.ProgressValue = 100;
                item.AnimatedProgressValue = 100;

                if (result.Success)
                {
                    item.OutputPath = result.OutputPath;
                    item.StatusText = result.Summary;
                    item.DetailsText = $"{result.OutputWidth}×{result.OutputHeight} • {result.OutputFrames}/{result.OriginalFrames} frames • {Path.GetFileName(result.OutputPath)}";
                    item.StatusBadgeText = "DONE";
                    item.BadgeBgBrush = AccentSoftBrush;
                    item.BadgeFgBrush = AccentBrush;
                    item.CardBorderBrush = AccentBorderBrush;
                    item.StatusBrush = AccentBrush;
                    item.BarBrush = DoneGradient;
                    item.ShowOpenButton = Visibility.Visible;

                    if (result.OriginalBytes > 0 && result.CompressedBytes < result.OriginalBytes)
                    {
                        double savedPct = (1.0 - (double)result.CompressedBytes / result.OriginalBytes) * 100.0;
                        item.SavingsBadgeText = $"-{savedPct:F0}%";
                        item.ShowSavingsBadge = Visibility.Visible;
                    }
                }
                else if (string.Equals(result.Summary, "Cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    MarkCancelled(item);
                }
                else
                {
                    item.StatusText = $"{result.Summary}: {result.ErrorMessage}";
                    item.StatusBadgeText = "ERROR";
                    item.BadgeBgBrush = ErrorSoftBrush;
                    item.BadgeFgBrush = ErrorBrush;
                    item.CardBorderBrush = ErrorBrush;
                    item.StatusBrush = ErrorBrush;
                    item.BarBrush = ErrorBrush;
                }

                // Exact sync — no conflicting WPF DoubleAnimation!
                double donePct = (double)completedCount / Math.Max(1, totalBatch) * 100.0;
                OverallProgressBar.Value = donePct;
                OverallPercentText.Text = $"{(int)Math.Round(donePct)}%";
            }

            OverallProgressBar.Tag = "Idle";
            OverallProgressBar.Foreground = _cancelBatchRequested ? WarningBrush : DoneGradient;
            OverallProgressBar.Value = 100;
            OverallPercentText.Foreground = _cancelBatchRequested ? WarningBrush : AccentBrush;
            OverallPercentText.Text = _cancelBatchRequested ? "Cancelled" : "100%";
            FooterStatus.Text = _cancelBatchRequested
                ? "Batch cancelled. Ready for more GIFs."
                : "Done! All GIFs processed and saved.";
        }
        finally
        {
            easeTimer.Stop();
            CancelAllBtn.Visibility = Visibility.Collapsed;
            ClearListBtn.IsEnabled = true;
            _isProcessing = false;
        }
    }

    private static void MarkCancelled(GifJobItem item)
    {
        item.ProgressStateTag = "Idle";
        item.ShowCancelButton = Visibility.Collapsed;
        item.EtaText = "";
        item.StatusBadgeText = "CANCELLED";
        item.BadgeBgBrush = WarningSoftBrush;
        item.BadgeFgBrush = WarningBrush;
        item.CardBorderBrush = SubtleBorderBrush;
        item.StatusBrush = WarningBrush;
        item.BarBrush = WarningBrush;
        item.StatusText = "Cancelled by user.";
    }

    private static string FormatEta(double seconds)
    {
        int s = Math.Max(1, (int)Math.Ceiling(seconds));
        if (s < 60) return $"{s}s";
        int m = s / 60;
        int rem = s % 60;
        return $"{m}m {rem:D2}s";
    }

    private void CancelJob_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GifJobItem item)
        {
            item.StatusText = "Cancelling...";
            item.Cts?.Cancel();
        }
    }

    private void CancelAll_Click(object sender, RoutedEventArgs e)
    {
        _cancelBatchRequested = true;
        foreach (var item in _items)
        {
            item.Cts?.Cancel();
        }
    }

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path && File.Exists(path))
        {
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
    }

    private void OpenOutputFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path && File.Exists(path))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private void ClearList_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing) return;
        _items.Clear();
        EmptyStatePanel.Visibility = Visibility.Visible;
        OverallProgressBar.Visibility = Visibility.Collapsed;
        OverallProgressBar.Value = 0;
        OverallPercentText.Text = "";
        FooterStatus.Text = PresetCombo.SelectedItem is PresetConfig cfg
            ? $"Ready • Target under {cfg.LimitLabel}"
            : "Ready";
    }
}
