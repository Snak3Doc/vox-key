using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using VoxKey.App.Interop;
using VoxKey.Core.Models;

namespace VoxKey.App.Views;

/// <summary>
/// The pill near the bottom of the screen (spec §6.7, §9.1). Click-through, never focused,
/// out of Alt+Tab, and positioned on the monitor holding the foreground window.
/// </summary>
public partial class OverlayWindow : Window
{
    private const int BarCount = 12;
    private const double BarWidth = 3.0;
    private const double BarGap = 3.0;
    private const double BarMinHeight = 3.0;
    private const double BarMaxHeight = 24.0;
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(120);

    private readonly Rectangle[] _bars = new Rectangle[BarCount];

    /// <summary>Per-bar jitter so the bars look alive rather than moving as one block.</summary>
    private readonly double[] _barPhase = new double[BarCount];

    private readonly double[] _barHeight = new double[BarCount];
    private readonly Random _random = new();

    private bool _renderingHooked;
    private double _level;
    private OverlayState _state = OverlayState.Hidden;
    private DateTime _lastFrame = DateTime.UtcNow;

    public OverlayWindow()
    {
        InitializeComponent();
        BuildBars();

        for (var i = 0; i < BarCount; i++)
        {
            _barPhase[i] = _random.NextDouble() * Math.Tau;
            _barHeight[i] = BarMinHeight;
        }

        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, _) => Reposition();
        DpiChanged += (_, _) => Reposition();
    }

    public OverlayState State => _state;

    /// <summary>Latest microphone level, 0–1. Safe to call at any rate; drawing is at ~60 fps.</summary>
    public void SetLevel(double level) => _level = Math.Clamp(level, 0, 1);

    /// <summary>Switches the pill's contents and fades it in. <paramref name="text"/> is only used by text states.</summary>
    public void ShowState(OverlayState state, string? text = null)
    {
        if (state == OverlayState.Hidden)
        {
            HidePill();
            return;
        }

        _state = state;

        var showBars = state is OverlayState.Recording or OverlayState.HandsFree;
        Bars.Visibility = showBars ? Visibility.Visible : Visibility.Collapsed;
        LockIcon.Visibility = state == OverlayState.HandsFree ? Visibility.Visible : Visibility.Collapsed;
        Spinner.Visibility = state == OverlayState.Processing ? Visibility.Visible : Visibility.Collapsed;

        if (showBars)
        {
            Message.Visibility = Visibility.Collapsed;
        }
        else
        {
            Message.Text = text ?? DefaultText(state);
            Message.Visibility = Visibility.Visible;
        }

        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        Reposition();
        OverlayPlacement.ReassertTopmost(new WindowInteropHelper(this).Handle);
        HookRendering(true);
        Fade(to: 1.0);
    }

    /// <summary>Fades out and stops animating.</summary>
    public void HidePill()
    {
        if (_state == OverlayState.Hidden && !IsVisible)
        {
            return;
        }

        _state = OverlayState.Hidden;
        Fade(to: 0.0, then: () =>
        {
            HookRendering(false);
            Hide();
        });
    }

    /// <summary>Default wording for the text states (spec §9.1).</summary>
    public static string DefaultText(OverlayState state) => state switch
    {
        OverlayState.Processing => "Tidying…",
        OverlayState.NoTextField => "No text field – copied",
        OverlayState.AdminWindow => "Admin window – copied",
        OverlayState.NothingHeard => "Didn't catch that",
        _ => string.Empty,
    };

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        OverlayPlacement.MakeClickThroughToolWindow(new WindowInteropHelper(this).Handle);
        Reposition();
    }

    private void BuildBars()
    {
        for (var i = 0; i < BarCount; i++)
        {
            var bar = new Rectangle
            {
                Width = BarWidth,
                Height = BarMinHeight,
                RadiusX = BarWidth / 2,
                RadiusY = BarWidth / 2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(i == 0 ? 0 : BarGap, 0, 0, 0),
            };

            bar.SetResourceReference(Shape.FillProperty, "Brush.Overlay.Bar");
            _bars[i] = bar;
            Bars.Children.Add(bar);
        }
    }

    private void Reposition() => OverlayPlacement.CentreAboveTaskbar(this);

    private void HookRendering(bool on)
    {
        if (on == _renderingHooked)
        {
            return;
        }

        _renderingHooked = on;
        if (on)
        {
            _lastFrame = DateTime.UtcNow;
            CompositionTarget.Rendering += OnRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var deltaSeconds = Math.Clamp((now - _lastFrame).TotalSeconds, 0.0, 0.1);
        _lastFrame = now;

        if (_state == OverlayState.Processing)
        {
            SpinnerRotation.Angle = (SpinnerRotation.Angle + (deltaSeconds * 240)) % 360;
            return;
        }

        if (_state is not (OverlayState.Recording or OverlayState.HandsFree))
        {
            return;
        }

        for (var i = 0; i < BarCount; i++)
        {
            // Each bar wobbles around the shared level on its own phase, and the middle bars
            // lean a little taller, which is what makes the row read as a voice rather than
            // a progress bar.
            _barPhase[i] += deltaSeconds * (6.0 + (i % 4));
            var centreBias = 1.0 - (Math.Abs(i - ((BarCount - 1) / 2.0)) / BarCount);
            var wobble = 0.5 + (0.5 * Math.Sin(_barPhase[i]));
            var scaled = _level * centreBias * (0.55 + (0.45 * wobble));

            var target = BarMinHeight + (scaled * (BarMaxHeight - BarMinHeight));

            // Smooth towards the target so a 60 fps redraw of a 50 Hz level looks continuous.
            _barHeight[i] += (target - _barHeight[i]) * Math.Min(1.0, deltaSeconds * 18.0);
            _bars[i].Height = Math.Max(BarMinHeight, _barHeight[i]);
        }
    }

    private void Fade(double to, Action? then = null)
    {
        var animation = new DoubleAnimation(to, FadeDuration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };

        if (then is not null)
        {
            animation.Completed += (_, _) =>
            {
                // Another ShowState may have raced in while we were fading out.
                if (Math.Abs(Opacity) < 0.01 && _state == OverlayState.Hidden)
                {
                    then();
                }
            };
        }

        BeginAnimation(OpacityProperty, animation);
    }
}
