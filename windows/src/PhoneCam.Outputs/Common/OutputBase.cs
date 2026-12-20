using PhoneCam.Core;

namespace PhoneCam.Outputs.Common;

/// <summary>Stan wyjścia sieciowego (RTSP/SRT/NDI) do pokazania w UI.</summary>
public enum OutputState
{
    /// <summary>Wyłączone (nie uruchomiono albo zatrzymano).</summary>
    Stopped,
    /// <summary>Trwa uruchamianie.</summary>
    Starting,
    /// <summary>Działa, ale czeka (na odbiorcę, na obraz z telefonu, na ponowne połączenie).</summary>
    Waiting,
    /// <summary>Działa i wysyła dane.</summary>
    Running,
    /// <summary>Błąd. Gdy <see cref="OutputBase.IsRunning"/> = true, wyjście samo ponawia próbę.</summary>
    Error,
}

public sealed class OutputStatusChangedEventArgs : EventArgs
{
    public OutputStatusChangedEventArgs(OutputState state, string message)
    {
        State = state;
        Message = message;
    }

    public OutputState State { get; }
    public string Message { get; }
}

/// <summary>Migawka liczników wyjścia.</summary>
public readonly record struct OutputStats(int Clients, long TotalBytes, double BytesPerSecond, long DroppedFrames);

/// <summary>
/// Wspólna baza wyjść: status po polsku, zdarzenie zmiany statusu, liczniki klientów i przepływności.
/// Zdarzenia są wywoływane z wątków roboczych – UI musi przełączyć się na swój wątek (Dispatcher).
/// </summary>
public abstract class OutputBase : IDisposable
{
    private readonly object _statusGate = new();
    private readonly Timer _rateTimer;
    private OutputState _state = OutputState.Stopped;
    private string _status = "Wyłączone";
    private long _totalBytes;
    private long _dropped;
    private int _clients;
    private long _lastTotal;
    private long _lastTick = Environment.TickCount64;
    private double _bytesPerSecond;
    private int _disposed;

    protected OutputBase(string logTag)
    {
        LogTag = logTag;
        _rateTimer = new Timer(_ => UpdateRate(), null, 1000, 1000);
    }

    protected string LogTag { get; }

    /// <summary>Czy wyjście jest uruchomione (także gdy czeka na odbiorcę albo ponawia połączenie).</summary>
    public abstract bool IsRunning { get; }

    public OutputState State { get { lock (_statusGate) return _state; } }

    /// <summary>Opis stanu po polsku, gotowy do pokazania w UI.</summary>
    public string Status { get { lock (_statusGate) return _status; } }

    /// <summary>Liczba podłączonych odbiorców.</summary>
    public int ClientCount => Volatile.Read(ref _clients);

    /// <summary>Łączna liczba wysłanych bajtów od uruchomienia.</summary>
    public long TotalBytesSent => Interlocked.Read(ref _totalBytes);

    /// <summary>Przepływność z ostatniej sekundy (bajty/s).</summary>
    public double BytesPerSecond => Volatile.Read(ref _bytesPerSecond);

    /// <summary>Liczba klatek odrzuconych (przepełnione kolejki, wolni klienci).</summary>
    public long DroppedFrames => Interlocked.Read(ref _dropped);

    public OutputStats GetStats() => new(ClientCount, TotalBytesSent, BytesPerSecond, DroppedFrames);

    /// <summary>Zmiana stanu/komunikatu. Wołane z dowolnego wątku.</summary>
    public event EventHandler<OutputStatusChangedEventArgs>? StatusChanged;

    /// <summary>
    /// Wyjście potrzebuje klatki kluczowej (nowy odbiorca, ponowne połączenie, przepełniona kolejka).
    /// Aplikacja może wtedy poprosić telefon o keyframe. Wołane z dowolnego wątku.
    /// </summary>
    public event EventHandler? KeyFrameRequested;

    protected void SetStatus(OutputState state, string message)
    {
        lock (_statusGate)
        {
            if (_state == state && _status == message) return;
            _state = state;
            _status = message;
        }
        if (state == OutputState.Error) Log.Warn(LogTag, message);
        else Log.Info(LogTag, message);
        try { StatusChanged?.Invoke(this, new OutputStatusChangedEventArgs(state, message)); }
        catch (Exception ex) { Log.Error(LogTag, "Wyjątek w obsłudze StatusChanged", ex); }
    }

    protected void RequestKeyFrame()
    {
        try { KeyFrameRequested?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Log.Error(LogTag, "Wyjątek w obsłudze KeyFrameRequested", ex); }
    }

    protected void AddBytes(long count) => Interlocked.Add(ref _totalBytes, count);

    protected void AddDropped(long count = 1) => Interlocked.Add(ref _dropped, count);

    protected void SetClientCount(int count) => Volatile.Write(ref _clients, count);

    protected void ResetCounters()
    {
        Interlocked.Exchange(ref _totalBytes, 0);
        Interlocked.Exchange(ref _dropped, 0);
        Interlocked.Exchange(ref _lastTotal, 0);
        Volatile.Write(ref _bytesPerSecond, 0);
        Volatile.Write(ref _clients, 0);
    }

    /// <summary>Wywołanie metody sinka bez ryzyka wyjątku w wątku wołającym.</summary>
    protected void Guard(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { ReportSinkError(what, ex); }
    }

    protected void ReportSinkError(string what, Exception ex)
    {
        Log.Error(LogTag, $"Błąd w {what}", ex);
        SetStatus(OutputState.Error, $"Błąd wewnętrzny ({what}): {ex.Message}");
    }

    private void UpdateRate()
    {
        long now = Environment.TickCount64;
        long total = Interlocked.Read(ref _totalBytes);
        long dt = now - _lastTick;
        if (dt <= 0) return;
        long delta = total - Interlocked.Exchange(ref _lastTotal, total);
        Volatile.Write(ref _bytesPerSecond, delta < 0 ? 0 : delta * 1000.0 / dt);
        _lastTick = now;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { DisposeCore(); }
        catch (Exception ex) { Log.Error(LogTag, "Błąd przy zwalnianiu wyjścia", ex); }
        _rateTimer.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Zatrzymanie i zwolnienie zasobów (wywoływane raz).</summary>
    protected abstract void DisposeCore();
}
