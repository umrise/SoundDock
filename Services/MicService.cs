using NAudio.CoreAudioApi;

namespace SoundDock.Services;

/// <summary>Управление микрофоном и чтение показаний системного измерителя аудиоуровня.</summary>
public sealed class MicService : AudioEndpointService
{
    // Only undo a mute caused by this slider on the same endpoint.
    private string? _mutedBySlider;

    private float _levelBeforeZero;

    public MicService(string? preferredId) : base(DataFlow.Capture, "Микрофон не найден", preferredId)
    {
        StateChanged += () =>
        {
            if (DeviceId != _mutedBySlider || !IsMuted || Volume > 0)
                _mutedBySlider = null;
        };
    }

    public float Sensitivity => Volume;
    public float Level => ReadPeak();

    public void SetSensitivity(float level01)
    {
        if (!IsAvailable || !float.IsFinite(level01)) return;
        string device = DeviceId;
        if (level01 <= 0)
        {
            bool wasLive = !IsMuted;
            float previous = Volume;
            if (wasLive) SetMute(true);
            if (DeviceId != device) return;
            SetVolume(0);
            if (wasLive && DeviceId == device && IsMuted && Volume == 0)
            {
                _mutedBySlider = device;
                _levelBeforeZero = previous;
            }
            return;
        }

        bool resume = _mutedBySlider == device && IsMuted && Volume == 0;
        SetVolume(level01);
        if (resume && DeviceId == device && IsMuted && Volume > 0)
            SetMute(false);
    }

    public void ToggleMicrophone()
    {
        if (_mutedBySlider == DeviceId && IsMuted && _levelBeforeZero > 0)
        {
            SetSensitivity(_levelBeforeZero);
            return;
        }
        _mutedBySlider = null;
        ToggleMute();
    }
}
