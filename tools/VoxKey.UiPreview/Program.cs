using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VoxKey.App.Interop;
using VoxKey.App.Services;
using VoxKey.App.ViewModels;
using VoxKey.App.Views;
using VoxKey.Core.Audio;
using VoxKey.Core.Downloads;
using VoxKey.Core.Gpu;
using VoxKey.Core.Models;
using VoxKey.Core.Pipeline;
using VoxKey.Core.Settings;
using VoxKey.Core.Startup;

namespace VoxKey.UiPreview;

/// <summary>
/// Developer harness: renders each VoxKey window to a PNG in both themes, so the light and
/// dark styling can be eyeballed without clicking through the app (spec §10 step 9).
/// Not shipped.
///
///   dotnet run --project tools/VoxKey.UiPreview -- &lt;output-directory&gt;
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "clipboard")
        {
            return ClipboardCheck();
        }

        if (args.Length > 0 && args[0] == "elevation")
        {
            return ElevationProbe(args.Length > 1 && int.TryParse(args[1], out var n) ? n : 15);
        }

        var outputDirectory = args.Length > 0
            ? args[0]
            : Path.Combine(Path.GetTempPath(), "voxkey-ui-preview");

        Directory.CreateDirectory(outputDirectory);

        // This tool hosts VoxKey's windows rather than running VoxKey itself, so it brings
        // its own Application whose resources merge VoxKey's dictionaries by absolute pack URI.
        var application = new PreviewApp();
        application.InitializeComponent();

        var settingsPath = Path.Combine(Path.GetTempPath(), "voxkey-ui-preview", "settings.json");
        var settingsService = new SettingsService(settingsPath);
        var settings = settingsService.Load();
        settings.CustomVocabulary = ["SnakeDoc", "Firestore", "Parakeet", "VoxKey"];

        var theme = new ThemeService();
        using var audio = new AudioCaptureService();
        using var cues = new SoundCueService();

        var gpu = new GpuService().Detect();
        if (!gpu.IsUsable)
        {
            gpu = new GpuDetectionResult(
                GpuFailure.None,
                new GpuInfo("NVIDIA GeForce RTX 3060", 6144, 12_080, "566.36", 1),
                null);
        }

        var state = new AppState { Parakeet = ModelStatus.Ready, Llm = ModelStatus.Ready };

        foreach (var dark in new[] { false, true })
        {
            theme.Apply(dark ? AppTheme.Dark : AppTheme.Light);
            var suffix = dark ? "dark" : "light";

            var viewModel = new SettingsViewModel(
                settings, settingsService, audio, theme, new StartWithWindows(),
                cues, state, gpu, _ => { });

            Capture(new SettingsWindow(viewModel, theme), Path.Combine(outputDirectory, $"settings-{suffix}.png"));

            if (!dark)
            {
                ReportFooterWidth(viewModel);
            }

            // The window scrolls at its shipping height, so also capture it tall enough to
            // show every section at once - otherwise a review only ever sees the top third.
            var tall = new SettingsWindow(viewModel, theme) { Height = 1400 };
            Capture(tall, Path.Combine(outputDirectory, $"settings-full-{suffix}.png"));

            viewModel.Dispose();

            Capture(
                new GpuDialog(new GpuDetectionResult(GpuFailure.CudaTooOld, gpu.Info, "The driver supports CUDA 11.8; VoxKey needs CUDA 12 or newer."), theme),
                Path.Combine(outputDirectory, $"gpu-dialog-{suffix}.png"));

            var downloads = new ModelDownloadService(Path.Combine(Path.GetTempPath(), "voxkey-ui-preview", "models"));
            var downloadViewModel = new ModelDownloadViewModel(downloads, ModelCatalog.All);
            downloadViewModel.Rows[0].Fraction = 0.62;
            downloadViewModel.Rows[0].Status = "encoder.onnx — 62%";
            downloadViewModel.Rows[1].Status = "Waiting…";
            Capture(new DownloadWindow(downloadViewModel, theme) { }, Path.Combine(outputDirectory, $"download-{suffix}.png"), run: false);
        }

        Console.WriteLine(outputDirectory);
        return 0;
    }

    /// <summary>
    /// Reports, once a second, what the paste step thinks of whatever window currently has
    /// focus. Used to verify the elevation check against a real elevated window, which cannot
    /// be done from a unit test.
    /// </summary>
    private static int ElevationProbe(int seconds)
    {
        var log = new VoxKey.Core.Logging.NullLog();
        Console.WriteLine($"Probing the foreground window once a second for {seconds}s.");
        Console.WriteLine("Click the window you want checked; this tool does not need focus.");
        Console.WriteLine();
        Console.WriteLine($"{"class",-28} {"no-text-field",-14} elevated");

        var seen = new HashSet<string>();

        for (var i = 0; i < seconds; i++)
        {
            var window = ForegroundWindowInfo.Current();
            var className = ForegroundWindowInfo.GetClassName(window) ?? "(none)";
            var nonText = ForegroundWindowInfo.IsNonTextWindow(window);
            var elevated = ForegroundWindowInfo.IsElevatedRelativeToUs(window, log);

            var line = $"{className,-28} {nonText,-14} {elevated}";
            if (seen.Add(line))
            {
                Console.WriteLine(line);
            }

            Thread.Sleep(1000);
        }

        return 0;
    }

    /// <summary>
    /// Exercises the paste step's clipboard handling for real (spec §6.5): snapshot the
    /// user's clipboard, write dictated text with the history-exclusion formats, then restore
    /// — and confirm the original survived. This is the part most likely to lose someone's
    /// clipboard, and it needs an STA thread, so it lives here rather than in the unit tests.
    /// </summary>
    private static int ClipboardCheck()
    {
        _ = new PreviewApp();
        var failures = 0;

        void Check(string what, bool ok)
        {
            Console.WriteLine($"  [{(ok ? "pass" : "FAIL")}] {what}");
            if (!ok)
            {
                failures++;
            }
        }

        const string original = "VoxKey clipboard test: the user's own clipboard contents.";
        const string dictated = "This is the dictated text that should be pasted.";

        Clipboard.SetText(original);
        Console.WriteLine("Clipboard seeded with stand-in user content.");

        var paster = new PasteService();

        // The desktop and taskbar must be recognised as "nowhere to paste", which is what
        // makes the app fall back to leaving the text on the clipboard.
        var outcome = paster.Paste(dictated);
        Console.WriteLine($"Paste outcome with this console in focus: {outcome}");

        Check("the dictated text reached the clipboard",
            Clipboard.ContainsText() && Clipboard.GetText() == dictated);

        Check("Win+V history exclusion format was set",
            Clipboard.GetDataObject()?.GetDataPresent("CanIncludeInClipboardHistory") == true);

        Check("cloud clipboard exclusion format was set",
            Clipboard.GetDataObject()?.GetDataPresent("CanUploadToCloudClipboard") == true);

        Check("clipboard-monitor exclusion format was set",
            Clipboard.GetDataObject()?.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") == true);

        // Restoring is deferred ~150 ms on the dispatcher, so let it run.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && Clipboard.GetText() != original)
        {
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { }, System.Windows.Threading.DispatcherPriority.Background);
            Thread.Sleep(50);
        }

        if (outcome == PasteOutcome.Pasted)
        {
            Check("the original clipboard was restored afterwards", Clipboard.GetText() == original);
        }
        else
        {
            // The no-text-field and admin fallbacks deliberately leave the text behind.
            Check("the fallback left the dictated text on the clipboard", Clipboard.GetText() == dictated);
            Clipboard.SetText(original);
        }

        Console.WriteLine(failures == 0 ? "All clipboard checks passed." : $"{failures} check(s) failed.");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// Shows the window far off-screen so WPF lays it out for real, renders it, then closes
    /// it. Rendering an unshown window gives empty visuals.
    /// </summary>
    private static void Capture(Window window, string path, bool run = true)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -10_000;
        window.Top = -10_000;
        window.ShowInTaskbar = false;
        window.Show();
        window.UpdateLayout();

        // Let bindings and any Loaded handlers settle before the snapshot.
        Pump();

        var width = (int)Math.Ceiling(window.ActualWidth);
        var height = (int)Math.Ceiling(window.ActualHeight);
        var content = (FrameworkElement)window.Content;

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(
                window.Background ?? Brushes.White,
                null,
                new Rect(0, 0, width, height));
            context.DrawRectangle(new VisualBrush(content), null,
                new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        }

        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);

        window.Closing += (_, e) => e.Cancel = false;
        window.Hide();
        Console.WriteLine($"wrote {path} ({width}x{height})");
    }

    private static void Pump()
    {
        for (var i = 0; i < 4; i++)
        {
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
    }

    /// <summary>
    /// Prints how wide the Settings footer wants to be. The window is sized from this rather
    /// than from a guess, because the status line trims silently when it does not fit and the
    /// GPU/CPU marker is the first thing lost.
    /// </summary>
    private static void ReportFooterWidth(SettingsViewModel viewModel)
    {
        const double FooterPadding = 20 * 2;   // Border Padding="20,10"
        const double Gap = 16;                 // the hint's left margin

        var status = MeasureCaption(viewModel.StatusFooter);
        var hint = Math.Max(
            MeasureCaption("Changes apply instantly"),
            MeasureCaption("Restart VoxKey to apply"));

        Console.WriteLine($"footer needs {status + Gap + hint + FooterPadding:N0}px " +
                          $"(status {status:N0} + gap {Gap} + hint {hint:N0} + padding {FooterPadding})");
        Console.WriteLine($"  status: {viewModel.StatusFooter}");
    }

    private static double MeasureCaption(string text)
    {
        var block = new System.Windows.Controls.TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 12,
        };

        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return block.DesiredSize.Width;
    }
}
