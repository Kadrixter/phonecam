using System.ComponentModel;
using System.Diagnostics;
using PhoneCam.Core;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.VirtualCamera;

/// <summary>Stan wirtualnej kamery.</summary>
public enum VirtualCameraState
{
    /// <summary>System starszy niż Windows 11 (22000) – funkcja niedostępna.</summary>
    Unsupported,
    /// <summary>Komponent COM (PhoneCamVCam.dll) nie jest zarejestrowany w HKLM.</summary>
    NotRegistered,
    /// <summary>Kamera wyłączona.</summary>
    Stopped,
    /// <summary>Trwa tworzenie kamery.</summary>
    Starting,
    /// <summary>Kamera istnieje w systemie (widoczna w Zoom/Teams/OBS...).</summary>
    Active,
    /// <summary>Ostatnia próba uruchomienia się nie powiodła (szczegóły w Status).</summary>
    Error,
}

/// <summary>
/// Wirtualna kamera Windows 11 "PhoneCam" (MFCreateVirtualCamera + własne źródło mediów).
/// Odbiera zdekodowane klatki NV12, skaluje je do rozmiaru wybranego przez aplikację, która
/// czyta kamerę (1920x1080 lub 1280x720), z zachowaniem proporcji, i przekazuje do źródła
/// w usłudze Frame Server przez pamięć współdzieloną.
///
/// Wątki: <see cref="OnDecodedFrame"/> z wątku dekodera (nie blokuje – gdy zajęte, klatka jest
/// pomijana), pozostałe metody z dowolnego wątku. <see cref="StatusChanged"/> może przyjść
/// z dowolnego wątku – UI musi przełączyć się na Dispatcher.
/// W procesie powinna istnieć jedna aktywna instancja (kamera w DLL jest globalna).
/// </summary>
public sealed class VirtualCameraOutput : IDecodedVideoSink, IDisposable
{
    public const string DefaultFriendlyName = "PhoneCam";
    private const string LogTag = "VCam";
    private const int PollIntervalMs = 1000;

    private readonly string _sharedNamespace;
    private readonly object _stateLock = new();
    private readonly object _writeLock = new();
    private readonly Timer _pollTimer;
    private SharedFrameWriter? _writer;
    private VirtualCameraState _state;
    private string _status;
    private string _friendlyName = DefaultFriendlyName;
    private bool _consumerActive;
    private (int Width, int Height) _requestedSize = (SharedFrameLayout.MaxWidth, SharedFrameLayout.MaxHeight);
    private long _framesWritten;
    private long _framesDropped;
    private bool _writeErrorLogged;
    private bool _disposed;

    public VirtualCameraOutput() : this(SharedFrameLayout.DefaultNamespace)
    {
    }

    /// <param name="sharedNamespace">Prefiks nazw pamięci współdzielonej (testy używają "Local\...").</param>
    internal VirtualCameraOutput(string sharedNamespace)
    {
        _sharedNamespace = sharedNamespace;
        _pollTimer = new Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);
        (_state, _status) = InitialState();
    }

    /// <summary>Windows 11 (kompilacja 22000 lub nowsza) – wymagane przez MFCreateVirtualCamera.</summary>
    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>Czy źródło mediów jest zarejestrowane w HKLM i plik DLL z rejestru istnieje.</summary>
    public static bool IsRegistered => VirtualCameraNative.GetRegisteredDllPath() is { Length: > 0 } path && File.Exists(path);

    /// <summary>Ścieżka PhoneCamVCam.dll dostarczonej z aplikacją (null, gdy brak).</summary>
    public static string? ComponentPath => VirtualCameraNative.FindDllPath();

    /// <summary>CLSID źródła mediów zarejestrowanego w COM.</summary>
    public static Guid SourceClsid => VirtualCameraNative.SourceClsid;

    public VirtualCameraState State { get { lock (_stateLock) return _state; } }

    /// <summary>Opis stanu po polsku, gotowy do pokazania w UI.</summary>
    public string Status { get { lock (_stateLock) return _status; } }

    /// <summary>Zmiana <see cref="State"/>, <see cref="Status"/> lub <see cref="ConsumerActive"/>. Dowolny wątek.</summary>
    public event EventHandler? StatusChanged;

    public bool IsRunning => State == VirtualCameraState.Active;

    /// <summary>Czy jakaś aplikacja (Zoom, Teams, OBS...) aktualnie czyta obraz z kamery.</summary>
    public bool ConsumerActive { get { lock (_stateLock) return _consumerActive; } }

    /// <summary>Rozmiar wybrany przez aplikację czytającą kamerę (domyślnie 1920x1080).</summary>
    public (int Width, int Height) RequestedSize { get { lock (_stateLock) return _requestedSize; } }

    public long FramesWritten => Interlocked.Read(ref _framesWritten);
    public long FramesDropped => Interlocked.Read(ref _framesDropped);

    /// <summary>
    /// Tworzy i uruchamia kamerę o podanej nazwie. Blokuje do kilkuset ms (Frame Server),
    /// więc z UI lepiej wołać <see cref="StartAsync"/>. Zwraca true, gdy kamera działa.
    /// </summary>
    public bool Start(string friendlyName = DefaultFriendlyName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string name = string.IsNullOrWhiteSpace(friendlyName) ? DefaultFriendlyName : friendlyName.Trim();

        lock (_stateLock)
        {
            if (_state == VirtualCameraState.Active && _friendlyName == name) return true;
        }
        if (State == VirtualCameraState.Active) Stop();

        if (!IsSupported)
        {
            SetState(VirtualCameraState.Unsupported, UnsupportedText);
            return false;
        }
        if (!IsRegistered)
        {
            SetState(VirtualCameraState.NotRegistered, NotRegisteredText);
            return false;
        }

        var api = VirtualCameraNative.TryLoad(out string? loadError);
        if (api == null)
        {
            SetState(VirtualCameraState.Error, loadError ?? "Nie można załadować komponentu wirtualnej kamery.");
            return false;
        }

        SetState(VirtualCameraState.Starting, "Uruchamianie wirtualnej kamery…");

        // Wywołanie na wątku z puli (MTA) – obiekty Media Foundation nie mogą zależeć od STA wątku UI.
        var (hr, nativeText) = Task.Run(() => CallStart(api, name)).GetAwaiter().GetResult();
        if (hr < 0)
        {
            var (state, text) = DescribeStartError(hr, nativeText);
            Log.Warn(LogTag, $"Start nieudany: 0x{hr:X8} {nativeText}");
            SetState(state, text);
            return false;
        }

        lock (_writeLock)
        {
            _writer?.Dispose();
            _writer = new SharedFrameWriter(_sharedNamespace);
            _writer.TryConnect();
            _writeErrorLogged = false;
        }
        lock (_stateLock) _friendlyName = name;
        Log.Info(LogTag, $"Wirtualna kamera uruchomiona: {name}");
        SetState(VirtualCameraState.Active, ActiveText(name, false, RequestedSize));
        _pollTimer.Change(0, PollIntervalMs);
        return true;
    }

    public Task<bool> StartAsync(string friendlyName = DefaultFriendlyName) => Task.Run(() => Start(friendlyName));

    /// <summary>Usuwa kamerę z systemu (aplikacje, które jej używały, stracą obraz).</summary>
    public void Stop()
    {
        _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);

        // DLL ładujemy tylko przy Start – jeśli nie była załadowana, kamery na pewno nie ma.
        var api = VirtualCameraNative.LoadedApi;
        bool wasRunning = State is VirtualCameraState.Active or VirtualCameraState.Starting;
        if (api != null)
        {
            Task.Run(() => CallStop(api)).GetAwaiter().GetResult();
        }

        lock (_writeLock)
        {
            _writer?.Dispose();
            _writer = null;
        }
        lock (_stateLock)
        {
            _consumerActive = false;
        }

        var (state, text) = InitialState();
        if (wasRunning)
        {
            Log.Info(LogTag, "Wirtualna kamera zatrzymana");
        }
        SetState(state, text);
    }

    public Task StopAsync() => Task.Run(Stop);

    /// <summary>
    /// Rejestruje PhoneCamVCam.dll z katalogu aplikacji przez regsvr32 z podniesieniem uprawnień
    /// (okno UAC). Zwraca true, gdy po rejestracji komponent jest widoczny w HKLM.
    /// </summary>
    public bool RegisterComponentElevated()
    {
        string? path = ComponentPath;
        if (path == null)
        {
            SetState(VirtualCameraState.Error, $"Brak pliku {VirtualCameraNative.DllFileName} obok aplikacji – zainstaluj PhoneCam ponownie.");
            return false;
        }

        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "regsvr32.exe"), $"/s \"{path}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(info);
            if (process == null)
            {
                SetState(VirtualCameraState.Error, "Nie udało się uruchomić regsvr32.");
                return false;
            }
            process.WaitForExit();
            if (process.ExitCode != 0 || !IsRegistered)
            {
                SetState(VirtualCameraState.Error, $"Rejestracja komponentu nie powiodła się (kod {process.ExitCode}).");
                return false;
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            SetState(VirtualCameraState.NotRegistered, "Anulowano rejestrację – bez zgody administratora wirtualna kamera nie zadziała.");
            return false;
        }
        catch (Win32Exception ex)
        {
            SetState(VirtualCameraState.Error, $"Nie udało się zarejestrować komponentu: {ex.Message}");
            return false;
        }

        Log.Info(LogTag, $"Zarejestrowano komponent: {path}");
        if (State != VirtualCameraState.Active)
            SetState(VirtualCameraState.Stopped, "Komponent zarejestrowany – możesz włączyć wirtualną kamerę.");
        return true;
    }

    public Task<bool> RegisterComponentElevatedAsync() => Task.Run(RegisterComponentElevated);

    /// <inheritdoc />
    public void OnDecodedFrame(DecodedFrame frame)
    {
        if (frame == null || Volatile.Read(ref _disposed)) return;
        // Bez czekania: jeśli Stop/Poll trzyma blokadę, ta klatka przepada.
        if (!Monitor.TryEnter(_writeLock)) { Interlocked.Increment(ref _framesDropped); return; }
        try
        {
            var writer = _writer;
            // Gdy nikt nie czyta kamery, nie marnujemy CPU na skalowanie.
            if (writer == null || !writer.IsConnected || !writer.ConsumerActive) return;
            if (writer.WriteFrame(frame))
                Interlocked.Increment(ref _framesWritten);
            else
                Interlocked.Increment(ref _framesDropped);
        }
        catch (ArgumentException ex)
        {
            Interlocked.Increment(ref _framesDropped);
            if (!_writeErrorLogged)
            {
                _writeErrorLogged = true;
                Log.Warn(LogTag, "Pominięto nieprawidłową klatkę", ex);
            }
        }
        finally
        {
            Monitor.Exit(_writeLock);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        try
        {
            if (State is VirtualCameraState.Active or VirtualCameraState.Starting) Stop();
        }
        finally
        {
            _disposed = true;
            _pollTimer.Dispose();
            lock (_writeLock)
            {
                _writer?.Dispose();
                _writer = null;
            }
        }
    }

    // ---- wewnętrzne ---------------------------------------------------------------------------

    internal const string UnsupportedText = "Wirtualna kamera wymaga Windows 11 (kompilacja 22000 lub nowsza).";
    internal const string NotRegisteredText =
        "Nie zarejestrowano komponentu – uruchom instalator albo kliknij Zarejestruj (wymaga uprawnień administratora).";
    internal const string StoppedText = "Wirtualna kamera wyłączona";

    internal static string ActiveText(string name, bool consumer, (int Width, int Height) size) => consumer
        ? $"Wirtualna kamera aktywna – {name} (w użyciu, {size.Width}×{size.Height})"
        : $"Wirtualna kamera aktywna – {name}";

    private static (VirtualCameraState, string) InitialState()
    {
        if (!IsSupported) return (VirtualCameraState.Unsupported, UnsupportedText);
        if (!IsRegistered) return (VirtualCameraState.NotRegistered, NotRegisteredText);
        return (VirtualCameraState.Stopped, StoppedText);
    }

    private static unsafe (int Hr, string Text) CallStart(VirtualCameraNative.Api api, string name)
    {
        int hr;
        fixed (char* p = name)
        {
            hr = api.Start(p);
        }
        return (hr, hr < 0 ? api.LastErrorText() : string.Empty);
    }

    private static unsafe void CallStop(VirtualCameraNative.Api api) => api.Stop();

    private static (VirtualCameraState, string) DescribeStartError(int hr, string nativeText)
    {
        string code = $"0x{hr:X8}";
        return hr switch
        {
            VirtualCameraNative.RegdbEClassNotReg => (VirtualCameraState.NotRegistered, NotRegisteredText),
            VirtualCameraNative.ErrorNotSupportedHr => (VirtualCameraState.Unsupported, UnsupportedText),
            VirtualCameraNative.EAccessDenied => (VirtualCameraState.Error,
                $"Brak dostępu do kamery – sprawdź Ustawienia > Prywatność i ochrona > Kamera (kod {code})."),
            _ => (VirtualCameraState.Error, string.IsNullOrEmpty(nativeText)
                ? $"Nie udało się uruchomić wirtualnej kamery (kod {code})."
                : $"Nie udało się uruchomić wirtualnej kamery: {nativeText}."),
        };
    }

    private void Poll()
    {
        if (Volatile.Read(ref _disposed)) return;
        bool consumer;
        (int, int) size;
        lock (_writeLock)
        {
            var writer = _writer;
            if (writer == null) return;
            // Bez SeCreateGlobalPrivilege kanał tworzy dopiero źródło w Frame Serverze – ponawiamy co sekundę.
            if (!writer.IsConnected) writer.TryConnect();
            consumer = writer.IsConnected && writer.ConsumerActive;
            size = writer.RequestedSize;
        }

        bool changed;
        string name;
        lock (_stateLock)
        {
            if (_state != VirtualCameraState.Active) return;
            changed = consumer != _consumerActive || size != _requestedSize;
            _consumerActive = consumer;
            _requestedSize = size;
            name = _friendlyName;
        }
        if (changed)
        {
            SetState(VirtualCameraState.Active, ActiveText(name, consumer, size));
        }
    }

    private void SetState(VirtualCameraState state, string status)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _state != state || _status != status;
            _state = state;
            _status = status;
        }
        if (changed)
        {
            try
            {
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Log.Error(LogTag, "Wyjątek w obsłudze StatusChanged", ex);
            }
        }
    }
}
