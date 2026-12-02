using System.Windows;
using VoxKey.App.Services;
using VoxKey.Core.Gpu;

namespace VoxKey.App.Views;

/// <summary>
/// Shown when the startup GPU gate fails. Closing it ends the app (spec §3.21, §9.4).
/// A custom window rather than MessageBox, because MessageBox cannot be themed.
/// </summary>
public partial class GpuDialog : Window
{
    public GpuDialog(GpuDetectionResult result, ThemeService theme)
    {
        InitializeComponent();
        theme.Register(this);

        DetailText.Text = result.Detail ?? result.Failure switch
        {
            GpuFailure.NoNvidiaDriver => "No NVIDIA driver was found on this machine.",
            GpuFailure.NoDevice => "The NVIDIA driver is installed but reports no graphics card.",
            GpuFailure.CudaTooOld => "The installed driver is older than CUDA 12.",
            _ => "The graphics card could not be queried.",
        };

        if (result.Info is { } info)
        {
            DetailText.Text += $"{Environment.NewLine}{Environment.NewLine}Detected: {info}";
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
