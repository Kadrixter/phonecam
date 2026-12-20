namespace PhoneCam.Outputs.Common;

/// <summary>
/// Zamienia timestampy telefonu (µs) na monotoniczny czas mediów zaczynający się od 0.
/// Przy skoku zegara (ponowne połączenie, inny telefon) oś czasu jest kontynuowana zamiast cofać się.
/// Wspólna dla wideo i audio, więc zachowuje synchronizację między nimi. Bezpieczna wątkowo.
/// </summary>
public sealed class MediaTimeline
{
    /// <summary>Dopuszczalne cofnięcie (audio i wideo mogą przychodzić lekko poprzestawiane).</summary>
    private const long MaxBackwardUs = 2_000_000;
    /// <summary>Większa przerwa niż ta traktowana jest jako nieciągłość.</summary>
    private const long MaxForwardUs = 10_000_000;
    private const long GapAfterDiscontinuityUs = 33_333;

    private readonly object _gate = new();
    private bool _started;
    private long _phoneBase;
    private long _mediaBase;
    private long _lastPhone;
    private long _lastMedia;

    public bool IsStarted { get { lock (_gate) return _started; } }

    public long ToMediaUs(long phoneUs)
    {
        lock (_gate)
        {
            if (!_started)
            {
                _started = true;
                _phoneBase = phoneUs;
                _mediaBase = 0;
                _lastPhone = phoneUs;
            }
            else if (phoneUs < _lastPhone - MaxBackwardUs || phoneUs > _lastPhone + MaxForwardUs)
            {
                _phoneBase = phoneUs;
                _mediaBase = _lastMedia + GapAfterDiscontinuityUs;
                _lastPhone = phoneUs;
            }
            long media = _mediaBase + (phoneUs - _phoneBase);
            if (media < 0) media = 0;
            if (phoneUs > _lastPhone) _lastPhone = phoneUs;
            if (media > _lastMedia) _lastMedia = media;
            return media;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _started = false;
            _lastMedia = 0;
        }
    }
}
