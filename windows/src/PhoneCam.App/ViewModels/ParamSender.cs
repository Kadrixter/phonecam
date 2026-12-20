using System.Windows.Threading;
using PhoneCam.Protocol;

namespace PhoneCam.App.ViewModels;

/// <summary>
/// Kolejka zmian parametrów: scala kolejne zmiany w jeden patch, suwaki wysyłają z opóźnieniem (debounce),
/// a do telefonu idzie najwyżej jedno żądanie naraz. Wątek UI.
/// </summary>
public sealed class ParamSender
{
    private readonly Func<StreamParams, Task> _send;
    private readonly DispatcherTimer _timer;
    private StreamParams _pending = StreamParams.Empty;
    private bool _sending;

    public ParamSender(Func<StreamParams, Task> send, TimeSpan debounce)
    {
        _send = send;
        _timer = new DispatcherTimer { Interval = debounce };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            _ = FlushAsync();
        };
    }

    public bool HasPending => !_pending.IsEmpty || _sending;

    public void Queue(StreamParams patch, bool debounce)
    {
        _pending = _pending.Merge(patch);
        if (debounce)
        {
            _timer.Stop();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _ = FlushAsync();
        }
    }

    /// <summary>Porzuca niewysłane zmiany (np. po rozłączeniu).</summary>
    public void Clear()
    {
        _timer.Stop();
        _pending = StreamParams.Empty;
    }

    private async Task FlushAsync()
    {
        if (_sending) return;
        _sending = true;
        try
        {
            while (!_pending.IsEmpty)
            {
                var patch = _pending;
                _pending = StreamParams.Empty;
                await _send(patch);
            }
        }
        finally
        {
            _sending = false;
        }
    }
}
