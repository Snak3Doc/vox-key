using System.Collections.ObjectModel;
using System.Windows;
using VoxKey.Core.Downloads;
using VoxKey.Core.Logging;

namespace VoxKey.App.ViewModels;

/// <summary>One item's row in the first-run download window: a model, or the CUDA runtime.</summary>
public sealed class ModelDownloadRow : ObservableObject
{
    private double _fraction;
    private string _status = "Waiting…";
    private bool _done;

    public ModelDownloadRow(ModelDefinition model)
    {
        Model = model;
        DisplayName = model.DisplayName;
        TotalBytes = model.TotalBytes;
    }

    public ModelDownloadRow(CudaRuntimeService cudaRuntime, CudaFlavour flavour, bool forSpeech = false)
    {
        CudaRuntime = cudaRuntime;
        CudaFlavour = flavour;
        ForSpeech = forSpeech;
        DisplayName = forSpeech
            ? $"GPU acceleration for speech-to-text ({flavour.Id})"
            : $"GPU acceleration for AI cleanup ({flavour.Id})";
        TotalBytes = forSpeech ? flavour.SpeechBytes : flavour.TotalBytes;
    }

    /// <summary>True when this row installs the speech runtime rather than the LLM backend.</summary>
    public bool ForSpeech { get; }

    public ModelDefinition? Model { get; }

    public CudaRuntimeService? CudaRuntime { get; }

    public CudaFlavour? CudaFlavour { get; }

    public string DisplayName { get; }

    public long TotalBytes { get; }

    public string SizeText => TotalBytes > 0
        ? $"{TotalBytes / (1024.0 * 1024 * 1024):0.##} GB"
        : "size unknown";

    public double Fraction
    {
        get => _fraction;
        set
        {
            if (Set(ref _fraction, value))
            {
                Raise(nameof(Percent));
            }
        }
    }

    public double Percent => Fraction * 100;

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public bool Done
    {
        get => _done;
        set => Set(ref _done, value);
    }
}

/// <summary>
/// Drives the first-run download window (spec §3.22, §9.4). Downloads run one model at a
/// time; a failure leaves a Retry in place rather than starting over from zero, because the
/// partial files are kept.
/// </summary>
public sealed class ModelDownloadViewModel : ObservableObject
{
    private readonly ModelDownloadService _downloads;
    private readonly IAppLog _log;
    private CancellationTokenSource? _cts;

    private bool _running;
    private bool _finished;
    private string? _error;

    public ModelDownloadViewModel(
        ModelDownloadService downloads,
        IReadOnlyList<ModelDefinition> models,
        IAppLog? log = null,
        CudaRuntimeService? cudaRuntime = null,
        CudaFlavour? cudaFlavour = null,
        CudaRuntimeService? speechRuntime = null)
    {
        _downloads = downloads;
        _log = log ?? NullLog.Instance;

        Rows = [.. models.Select(model => new ModelDownloadRow(model))];

        if (cudaRuntime is not null && cudaFlavour is not null)
        {
            Rows.Add(new ModelDownloadRow(cudaRuntime, cudaFlavour));
        }

        if (speechRuntime is not null && cudaFlavour is not null)
        {
            Rows.Add(new ModelDownloadRow(speechRuntime, cudaFlavour, forSpeech: true));
        }
    }

    public ObservableCollection<ModelDownloadRow> Rows { get; }

    public string HelperText =>
        "Each file is checked against a known SHA-256 before it is used, and an interrupted " +
        "download picks up where it left off.";

    public bool IsRunning
    {
        get => _running;
        private set
        {
            if (Set(ref _running, value))
            {
                Raise(nameof(CanRetry));
            }
        }
    }

    /// <summary>True once every model is installed and verified.</summary>
    public bool IsFinished
    {
        get => _finished;
        private set => Set(ref _finished, value);
    }

    public string? Error
    {
        get => _error;
        private set
        {
            if (Set(ref _error, value))
            {
                Raise(nameof(HasError));
                Raise(nameof(CanRetry));
            }
        }
    }

    public bool HasError => Error is not null;

    public bool CanRetry => HasError && !IsRunning;

    public async Task RunAsync()
    {
        if (IsRunning)
        {
            return;
        }

        IsRunning = true;
        Error = null;
        _cts = new CancellationTokenSource();

        try
        {
            foreach (var row in Rows)
            {
                if (row.CudaRuntime is { } runtime && row.CudaFlavour is { } flavour)
                {
                    if (row.ForSpeech ? runtime.IsSpeechInstalled(flavour) : runtime.IsInstalled(flavour))
                    {
                        Complete(row);
                        continue;
                    }

                    row.Status = "Downloading…";
                    var cudaProgress = new Progress<DownloadProgress>(update =>
                    {
                        row.Fraction = update.Fraction;
                        row.Status = update.Fraction >= 1 ? "Unpacking…" : $"{update.Fraction:P0}";
                    });

                    var install = row.ForSpeech
                        ? runtime.InstallSpeechAsync(flavour, cudaProgress, _cts.Token)
                        : runtime.InstallAsync(flavour, cudaProgress, _cts.Token);

                    await install.ConfigureAwait(true);

                    Complete(row);
                    continue;
                }

                var model = row.Model!;
                if (_downloads.IsInstalled(model))
                {
                    Complete(row);
                    continue;
                }

                row.Status = "Downloading…";

                var progress = new Progress<DownloadProgress>(update =>
                {
                    row.Fraction = ModelFraction(model, update);
                    row.Status = $"{update.FileName} — {update.Fraction:P0}";
                });

                await _downloads.DownloadAsync(model, progress, _cts.Token).ConfigureAwait(true);
                Complete(row);
            }

            IsFinished = true;
        }
        catch (OperationCanceledException)
        {
            _log.Info("Model download cancelled.");
        }
        catch (ModelDownloadException ex)
        {
            _log.Error("Model download failed.", ex);
            Error = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Model download could not write to disk.", ex);
            Error = $"Could not save the model files: {ex.Message}";
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    public void Cancel() => _cts?.Cancel();

    private static void Complete(ModelDownloadRow row)
    {
        row.Fraction = 1;
        row.Status = "Ready";
        row.Done = true;
    }

    /// <summary>
    /// Turns one file's progress into the whole model's, so a four-file model shows one
    /// smooth bar rather than four that each restart at zero.
    /// </summary>
    private static double ModelFraction(ModelDefinition model, DownloadProgress update)
    {
        if (model.TotalBytes <= 0)
        {
            return update.Fraction;
        }

        var before = model.Files
            .TakeWhile(file => !string.Equals(file.Name, update.FileName, StringComparison.OrdinalIgnoreCase))
            .Sum(file => file.Bytes);

        return Math.Clamp((before + update.BytesReceived) / (double)model.TotalBytes, 0, 1);
    }
}
