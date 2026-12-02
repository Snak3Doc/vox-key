namespace VoxKey.Core.Audio;

/// <summary>
/// A selectable capture device. <see cref="Id"/> is null for the "System default" entry, which
/// is what <c>settings.inputDeviceId = null</c> means.
/// </summary>
public sealed record AudioDeviceInfo(string? Id, string Name)
{
    public static AudioDeviceInfo SystemDefault { get; } = new(null, "System default");

    public bool IsSystemDefault => Id is null;

    public override string ToString() => Name;
}
