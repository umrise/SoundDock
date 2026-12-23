namespace SoundDock.Services;

internal readonly record struct SpectrumEndpointReading(string Id, string Name, float Peak, bool Muted, float Volume)
{
    internal bool Audible => !Muted && Volume > 0 && float.IsFinite(Peak) && Peak > .0005f;
    internal bool Silenced => Muted || Volume <= 0;
}

/// <summary>Read-only endpoint routing; the Windows default remains untouched.</summary>
internal sealed class SpectrumEndpointSelector
{
    private const int ReturnToDefaultPolls = 2;
    private const int FallbackPolls = 3;
    private string? _candidate;
    private int _candidatePolls;

    internal void Reset()
    {
        _candidate = null;
        _candidatePolls = 0;
    }

    internal string? Select(string defaultId, string? currentId, bool currentSignal,
        IReadOnlyList<SpectrumEndpointReading> endpoints)
    {
        SpectrumEndpointReading? preferred = Find(endpoints, defaultId);
        SpectrumEndpointReading? current = Find(endpoints, currentId);
        string? candidate = null;

        // The default has priority whenever it is playing. A small delay keeps short
        // notifications on other devices from constantly moving the spectrum source.
        if (preferred is { Audible: true } && !Same(currentId, defaultId))
            candidate = defaultId;
        else if (currentSignal || current is { Audible: true })
        {
            Reset();
            return currentId;
        }
        else
        {
            SpectrumEndpointReading? best = null;
            foreach (var endpoint in endpoints)
            {
                if (!endpoint.Audible || Same(endpoint.Id, currentId)) continue;
                if (best == null || endpoint.Peak > best.Value.Peak)
                    best = endpoint;
            }
            candidate = best?.Id;
        }

        if (candidate == null)
        {
            Reset();
            // A disappeared fallback must not be kept if the default is still usable.
            return current == null && !string.IsNullOrEmpty(defaultId) ? defaultId : currentId;
        }
        if (!Same(candidate, _candidate))
        {
            _candidate = candidate;
            _candidatePolls = 0;
        }
        int threshold = Same(candidate, defaultId) ? ReturnToDefaultPolls : FallbackPolls;
        if (++_candidatePolls < threshold) return currentId;
        Reset();
        return candidate;
    }

    internal static SpectrumEndpointReading? Find(IReadOnlyList<SpectrumEndpointReading> endpoints, string? id)
    {
        foreach (var endpoint in endpoints)
            if (Same(endpoint.Id, id)) return endpoint;
        return null;
    }

    internal static bool Same(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
