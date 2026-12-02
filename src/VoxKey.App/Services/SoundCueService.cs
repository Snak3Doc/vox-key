using System.Media;
using System.Windows;
using VoxKey.Core.Logging;

namespace VoxKey.App.Services;

/// <summary>
/// The two short clicks that mark the start and end of a recording (spec §3.17, §10 step 15).
/// Both are preloaded, because a cue that arrives late is worse than no cue, and both are
/// quiet and ~18 ms long so they barely bleed into the recording.
/// </summary>
public sealed class SoundCueService : IDisposable
{
    private readonly IAppLog _log;
    private readonly SoundPlayer? _start;
    private readonly SoundPlayer? _stop;

    public SoundCueService(IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;
        _start = Load("cue-start.wav");
        _stop = Load("cue-stop.wav");
    }

    public bool Enabled { get; set; } = true;

    public void PlayStart() => Play(_start);

    /// <summary>Also used for cancel, which the spec gives the same cue as a normal stop.</summary>
    public void PlayStop() => Play(_stop);

    public void Dispose()
    {
        _start?.Dispose();
        _stop?.Dispose();
    }

    private void Play(SoundPlayer? player)
    {
        if (!Enabled || player is null)
        {
            return;
        }

        try
        {
            player.Play();
        }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException)
        {
            _log.Warn($"Could not play a sound cue: {ex.Message}");
        }
    }

    private SoundPlayer? Load(string fileName)
    {
        try
        {
            var uri = new Uri($"pack://application:,,,/VoxKey;component/Assets/{fileName}");
            var info = Application.GetResourceStream(uri)
                       ?? throw new InvalidOperationException($"Missing packed resource: {fileName}");

            // Copy out of the packed resource so the player owns a seekable stream.
            var memory = new MemoryStream();
            using (info.Stream)
            {
                info.Stream.CopyTo(memory);
            }

            memory.Position = 0;
            var player = new SoundPlayer(memory);
            player.Load();
            return player;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            _log.Error($"Could not load the sound cue {fileName}.", ex);
            return null;
        }
    }
}
