using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using VoxKey.App.Services;
using VoxKey.App.ViewModels;

namespace VoxKey.App.Views;

/// <summary>
/// The single Settings window (spec §9.3). Closing it hides it — the app keeps running in the
/// tray — and the microphone meter only runs while it is on screen.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;

    public SettingsWindow(SettingsViewModel viewModel, ThemeService theme)
    {
        _viewModel = viewModel;

        InitializeComponent();
        theme.Register(this);

        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;

        IsVisibleChanged += OnIsVisibleChanged;
        SizeChanged += (_, _) => UpdateLevelBar();
    }

    /// <summary>Brings an already-open window forward rather than opening a second one.</summary>
    public void ShowOrActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The tray icon is the app; closing this window must not quit.
        e.Cancel = true;
        Hide();
        base.OnClosing(e);
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            _viewModel.RefreshDevices();
            _viewModel.RefreshStatus();
            _viewModel.StartLevelMonitoring();
        }
        else
        {
            _viewModel.StopLevelMonitoring();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.Level))
        {
            UpdateLevelBar();
        }
    }

    private void UpdateLevelBar()
    {
        var track = LevelFill.Parent as FrameworkElement;
        var width = track?.ActualWidth ?? 0;
        LevelFill.Width = Math.Max(0, width * _viewModel.Level);
    }

    private void OnVocabularyKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (_viewModel.AddVocabularyCommand.CanExecute(null))
        {
            _viewModel.AddVocabularyCommand.Execute(null);
        }

        e.Handled = true;
    }
}
