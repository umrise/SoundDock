using NAudio.CoreAudioApi;

namespace SoundDock.Services;

/// <summary>Управление микрофоном и чтение показаний системного измерителя аудиоуровня.</summary>
public sealed class MicService(string? preferredId)
    : AudioEndpointService(DataFlow.Capture, "Микрофон не найден", preferredId)
{
    public float Sensitivity => Volume;
    public float Level => ReadPeak();

    public void SetSensitivity(float level01) => SetVolume(level01);
}
