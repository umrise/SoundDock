using NAudio.CoreAudioApi;

namespace SoundDock.Services;

public sealed class AudioDeviceItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsDefault { get; init; }
    public bool IsSystemDefault { get; init; }
    public DataFlow Flow { get; init; }
}

/// <summary>Управление громкостью и отключением звука устройства вывода.</summary>
public sealed class OutputService(string? preferredId)
    : AudioEndpointService(DataFlow.Render, "Нет устройства вывода", preferredId)
{
    public MMDevice? Device => CurrentDevice;
}
