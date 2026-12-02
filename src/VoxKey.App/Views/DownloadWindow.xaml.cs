using System.Windows;
using VoxKey.App.Services;
using VoxKey.App.ViewModels;

namespace VoxKey.App.Views;

/// <summary>
/// First-run model download (spec §9.4). Cancel ends the app, because VoxKey cannot work
/// without Parakeet; Finish lights up once everything has downloaded and verified.
/// </summary>
public partial class DownloadWindow : Window
{
    private readonly ModelDownloadViewModel _viewModel;

    public DownloadWindow(ModelDownloadViewModel viewModel, ThemeService theme)
    {
        _viewModel = viewModel;

        InitializeComponent();
        theme.Register(this);

        DataContext = viewModel;
        Loaded += async (_, _) => await _viewModel.RunAsync();
    }

    /// <summary>True when the user finished the download rather than cancelling.</summary>
    public bool Completed { get; private set; }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Cancel();
        Completed = false;
        Close();
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e) => await _viewModel.RunAsync();

    private void OnFinishClick(object sender, RoutedEventArgs e)
    {
        Completed = _viewModel.IsFinished;
        Close();
    }
}
