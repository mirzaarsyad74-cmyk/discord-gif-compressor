using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DiscordGifCompressor;

public sealed class GifJobItem : INotifyPropertyChanged
{
    private string _statusText = "Queued...";
    private string _detailsText = "";
    private Brush _statusBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));
    private Brush _barBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
    private Visibility _showOpenButton = Visibility.Collapsed;
    private Visibility _showProgressBar = Visibility.Visible;
    private double _progressValue;
    private double _animatedProgressValue;
    private string _etaText = "";
    private string _progressPercentText = "0%";
    private string _outputPath = "";

    public required string InputPath { get; init; }
    public required string FileName { get; init; }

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
            _progressValue = value;
            OnPropertyChanged();
            UpdateProgressLabel();
        }
    }

    public double AnimatedProgressValue
    {
        get => _animatedProgressValue;
        set { _animatedProgressValue = value; OnPropertyChanged(); }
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

    private void UpdateProgressLabel()
    {
        string pct = $"{(int)Math.Round(_progressValue)}%";
        ProgressPercentText = string.IsNullOrEmpty(_etaText) ? pct : $"{pct} • {_etaText}";
    }

    public string ProgressPercentText
    {
        get => _progressPercentText;
        private set { _progressPercentText = value; OnPropertyChanged(); }
    }

    public Visibility ShowProgressBar
    {
        get => _showProgressBar;
        set { _showProgressBar = value; OnPropertyChanged(); }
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

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class MainWindow : Window
{
    private sealed record OptionItem<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private readonly ObservableCollection<GifJobItem> _items = [];
    private readonly Queue<(GifJobItem Item, CompressionOptions Options)> _queue = [];
    private readonly string[] _startupArgs;
    private bool _isProcessing;

    private static readonly Brush AccentBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
    private static readonly Brush DefaultBorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105));
    private static readonly Brush DefaultCardBrush = new SolidColorBrush(Color.FromRgb(27, 35, 54));
    private static readonly Brush DragActiveCardBrush = new SolidColorBrush(Color.FromRgb(22, 46, 40));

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
            if (FooterStatus != null)
            {
                FooterStatus.Text = $"Target: under {cfg.LimitLabel}" + (cfg.MaxDimension > 0 ? $" (max {cfg.MaxDimension}px)" : "");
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
            // Keep tiny 0.15 MB safety margin when user enters exact round number like 20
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

        EmptyStateText.Visibility = Visibility.Collapsed;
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
        int totalBatch = _queue.Count;
        int completedCount = 0;

        OverallProgressBar.Visibility = Visibility.Visible;
        OverallProgressBar.BeginAnimation(ProgressBar.ValueProperty, null);
        OverallProgressBar.Value = 0;
        OverallPercentText.Text = "0%";

        GifJobItem? activeItem = null;
        double activeMilestoneCeiling = 15;
        var batchSw = Stopwatch.StartNew();
        var jobSw = new Stopwatch();
        double smoothedEtaSec = -1;
        double smoothedItemEta = -1;
        double smoothedBatchEta = -1;

        // 30ms UI timer for silky progress interpolation + live ETA updates
        var uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        uiTimer.Tick += (_, _) =>
        {
            if (activeItem == null) return;

            // Gentle creep only within the current stage ceiling so progress never falsely jumps to 90%
            if (activeItem.ProgressValue < activeMilestoneCeiling)
            {
                activeItem.ProgressValue = Math.Min(activeMilestoneCeiling, activeItem.ProgressValue + 0.04);
            }

            // Smoothly ease AnimatedProgressValue toward ProgressValue
            double diff = activeItem.ProgressValue - activeItem.AnimatedProgressValue;
            if (Math.Abs(diff) < 0.15)
            if (Math.Abs(diff) < 0.1)
                activeItem.AnimatedProgressValue = activeItem.ProgressValue;
            else
                activeItem.AnimatedProgressValue += diff * 0.22;

            // Gentle creep while a long Gifsicle pass is running so bar & ETA stay alive
            if (activeItem.ProgressValue >= 20 && activeItem.ProgressValue < 93)
            {
                activeItem.ProgressValue = Math.Min(93, activeItem.ProgressValue + 0.03);
            }
            double overall = ((completedCount + activeItem.AnimatedProgressValue / 100.0) / Math.Max(1, totalBatch)) * 100.0;
            OverallProgressBar.Value = overall;

            double elapsedSec = jobSw.Elapsed.TotalSeconds;
            if (activeItem.ProgressValue >= 12 && activeItem.ProgressValue < 99.5 && elapsedSec >= 1.2)
            double jobElapsed = jobSw.Elapsed.TotalSeconds;
            if (activeItem.ProgressValue >= 15 && activeItem.ProgressValue < 99 && jobElapsed >= 2.0)
            {
                double rawEta = elapsedSec * (100.0 - activeItem.ProgressValue) / activeItem.ProgressValue;
                smoothedEtaSec = smoothedEtaSec < 0 ? rawEta : (smoothedEtaSec * 0.85 + rawEta * 0.15);
                string etaStr = FormatEta(smoothedEtaSec);
                activeItem.EtaText = $"ETA {etaStr}";
                double rawItemEta = jobElapsed * (100.0 - activeItem.ProgressValue) / activeItem.ProgressValue;
                smoothedItemEta = smoothedItemEta < 0 ? rawItemEta : (smoothedItemEta * 0.88 + rawItemEta * 0.12);
                activeItem.EtaText = $"ETA {FormatEta(smoothedItemEta)}";

                double overall = ((completedCount + activeItem.AnimatedProgressValue / 100.0) / Math.Max(1, totalBatch)) * 100.0;
                OverallProgressBar.Value = overall;
                OverallPercentText.Text = $"{(int)Math.Round(overall)}% • ETA {etaStr}";
                double batchElapsed = batchSw.Elapsed.TotalSeconds;
                double rawBatchEta = overall > 1.0 ? batchElapsed * (100.0 - overall) / overall : smoothedItemEta * totalBatch;
                smoothedBatchEta = smoothedBatchEta < 0 ? rawBatchEta : (smoothedBatchEta * 0.88 + rawBatchEta * 0.12);
                OverallPercentText.Text = $"{(int)Math.Round(overall)}% • ETA {FormatEta(smoothedBatchEta)}";
            }
            else
            {
                double overall = ((completedCount + activeItem.AnimatedProgressValue / 100.0) / Math.Max(1, totalBatch)) * 100.0;
                OverallProgressBar.Value = overall;
                OverallPercentText.Text = $"{(int)Math.Round(overall)}%";
            }
        };
        uiTimer.Start();

        try
        {
            while (_queue.Count > 0)
            {
                totalBatch = Math.Max(totalBatch, completedCount + _queue.Count + 1);
                var (item, options) = _queue.Dequeue();
                activeItem = item;
                smoothedEtaSec = -1;
                activeMilestoneCeiling = 22;
                smoothedItemEta = -1;
                jobSw.Restart();
                item.EtaText = "Calculating ETA...";
                item.EtaText = "Estimating...";
                FooterStatus.Text = $"Compressing {item.FileName} ({completedCount + 1}/{totalBatch})...";

                var progress = new Progress<CompressionProgress>(p =>
                {
                    item.StatusText = p.Message;
                    if (p.Percent > item.ProgressValue)
                        item.ProgressValue = p.Percent;
                    activeMilestoneCeiling = Math.Min(96, Math.Max(activeMilestoneCeiling, p.Percent + 8));
                });

                var result = await GifCompressor.CompressAsync(item.InputPath, options, progress);
                completedCount++;
                activeItem = null;

                item.EtaText = "";
                item.ProgressValue = 100;
                item.AnimatedProgressValue = 100;

                if (result.Success)
                {
                    item.OutputPath = result.OutputPath;
                    item.StatusText = result.Summary;
                    item.DetailsText = $"{result.OutputWidth}×{result.OutputHeight} • {result.OutputFrames}/{result.OriginalFrames} frames • {Path.GetFileName(result.OutputPath)}";
                    item.StatusBrush = AccentBrush;
                    item.BarBrush = AccentBrush;
                    item.ShowOpenButton = Visibility.Visible;
                }
                else
                {
                    item.StatusText = $"{result.Summary}: {result.ErrorMessage}";
                    item.StatusBrush = ErrorBrush;
                    item.BarBrush = ErrorBrush;
                }

                double donePct = (double)completedCount / Math.Max(1, totalBatch) * 100.0;
                OverallProgressBar.BeginAnimation(ProgressBar.ValueProperty,
                    new DoubleAnimation(donePct, TimeSpan.FromMilliseconds(220)));
                OverallPercentText.Text = $"{(int)Math.Round(donePct)}%";
            }

            FooterStatus.Text = "Done! Ready for more GIFs.";
            OverallPercentText.Text = "100%";
        }
        finally
        {
            uiTimer.Stop();
            _isProcessing = false;
        }
    }

    private static string FormatEta(double seconds)
    {
        int s = Math.Max(1, (int)Math.Ceiling(seconds));
        if (s < 60) return $"{s}s";
        int m = s / 60;
        int rem = s % 60;
        return $"{m}m {rem:D2}s";
    }

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path && File.Exists(path))
        {
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
    }

    private void ClearList_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing) return;
        _items.Clear();
        EmptyStateText.Visibility = Visibility.Visible;
        OverallProgressBar.Visibility = Visibility.Collapsed;
        OverallProgressBar.Value = 0;
        OverallPercentText.Text = "";
        FooterStatus.Text = "Ready";
    }
}
