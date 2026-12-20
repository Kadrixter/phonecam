using System.Net;
using System.Net.Sockets;

namespace PhoneCam.Core.Connection;

/// <summary>
/// Obsługa adb.exe: lista urządzeń, przekierowania portów, obserwowanie podłączania (polling co 1,5 s
/// przez <c>adb devices -l</c> – prostsze i odporniejsze na restart serwera adb niż track-devices).
/// Wszystkie procesy bez okna konsoli i z limitem czasu. Metody rzucają tylko <see cref="PhoneCamException"/>.
/// </summary>
public sealed class AdbClient : IDisposable
{
    private const string Tag = "Adb";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartServerTimeout = TimeSpan.FromSeconds(20);

    private readonly SemaphoreSlim _serverLock = new(1, 1);
    private readonly object _watchGate = new();
    private int _watchers;
    private CancellationTokenSource? _watchCts;
    private IReadOnlyList<AdbDevice> _devices = Array.Empty<AdbDevice>();
    private string _devicesKey = "";

    /// <param name="adbPath">Ścieżka do adb.exe; domyślnie platform-tools\adb.exe obok aplikacji.</param>
    public AdbClient(string? adbPath = null)
    {
        AdbPath = adbPath ?? Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe");
    }

    public string AdbPath { get; }

    public bool IsAvailable => File.Exists(AdbPath);

    /// <summary>Port serwera adb (domyślnie 5037).</summary>
    public int ServerPort { get; init; } = 5037;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Ostatnio odczytana lista urządzeń.</summary>
    public IReadOnlyList<AdbDevice> Devices => Volatile.Read(ref _devices);

    /// <summary>Lista urządzeń się zmieniła (podłączenie, odłączenie, zmiana stanu). Wołane z wątku tła.</summary>
    public event EventHandler<IReadOnlyList<AdbDevice>>? DevicesChanged;

    /// <summary>Uruchamia adb z argumentami. Rzuca <see cref="PhoneCamException"/> (AdbNotFound/AdbFailed/Timeout).</summary>
    public async Task<ProcessResult> RunAsync(IEnumerable<string> args, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (!IsAvailable) throw new PhoneCamException(ErrorKind.AdbNotFound, ErrorMessages.AdbNotFound);
        var argList = args.ToList();
        try
        {
            var r = await ProcessRunner.RunAsync(AdbPath, argList, timeout ?? CommandTimeout, true, ct).ConfigureAwait(false);
            if (r.TimedOut)
            {
                Log.Warn(Tag, $"adb {string.Join(' ', argList)}: przekroczony czas");
                throw new PhoneCamException(ErrorKind.Timeout, "Program adb nie odpowiada. Odłącz i podłącz telefon albo uruchom ponownie aplikację.");
            }
            return r;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new PhoneCamException(ErrorKind.Cancelled, ErrorMessages.Cancelled);
        }
        catch (PhoneCamException) { throw; }
        catch (Exception ex)
        {
            Log.Error(Tag, $"Nie udało się uruchomić adb {string.Join(' ', argList)}", ex);
            throw new PhoneCamException(ErrorKind.AdbFailed, $"Nie udało się uruchomić adb: {ex.Message}", ex);
        }
    }

    /// <summary>Sprawdza, czy serwer adb słucha na porcie 5037; jeśli nie – uruchamia go.</summary>
    public async Task EnsureServerAsync(CancellationToken ct = default)
    {
        if (await IsServerRunningAsync(ct).ConfigureAwait(false)) return;
        await _serverLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await IsServerRunningAsync(ct).ConfigureAwait(false)) return;
            if (!IsAvailable) throw new PhoneCamException(ErrorKind.AdbNotFound, ErrorMessages.AdbNotFound);
            Log.Info(Tag, "Uruchamiam serwer adb");
            // Bez przechwytywania wyjścia: serwer adb działa dalej w tle i trzymałby potoki.
            ProcessResult r;
            try
            {
                r = await ProcessRunner.RunAsync(AdbPath, new[] { "start-server" }, StartServerTimeout, captureOutput: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new PhoneCamException(ErrorKind.Cancelled, ErrorMessages.Cancelled);
            }
            catch (Exception ex)
            {
                throw new PhoneCamException(ErrorKind.AdbFailed, $"Nie udało się uruchomić serwera adb: {ex.Message}", ex);
            }
            if (r.TimedOut || !await IsServerRunningAsync(ct).ConfigureAwait(false))
                throw new PhoneCamException(ErrorKind.AdbFailed,
                    "Nie udało się uruchomić serwera adb. Możliwe, że port 5037 zajmuje inny program (np. inna kopia adb) – zamknij go i spróbuj ponownie.");
        }
        finally
        {
            _serverLock.Release();
        }
    }

    private async Task<bool> IsServerRunningAsync(CancellationToken ct)
    {
        using var client = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(500);
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, ServerPort, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    /// <summary>Lista urządzeń (<c>adb devices -l</c>). Aktualizuje <see cref="Devices"/>.</summary>
    public async Task<IReadOnlyList<AdbDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        await EnsureServerAsync(ct).ConfigureAwait(false);
        var r = await RunAsync(new[] { "devices", "-l" }, ct: ct).ConfigureAwait(false);
        if (r.ExitCode != 0)
            throw new PhoneCamException(ErrorKind.AdbFailed, $"adb zwrócił błąd: {FirstLine(r.CombinedOutput)}");
        var list = AdbDeviceListParser.Parse(r.StdOut);
        UpdateDevices(list);
        return list;
    }

    /// <summary>
    /// Zwraca gotowe urządzenie o danym numerze seryjnym albo rzuca czytelny błąd
    /// (brak urządzeń, nie znaleziono, unauthorized, offline...).
    /// </summary>
    public async Task<AdbDevice> GetReadyDeviceAsync(string serial, CancellationToken ct = default)
    {
        var list = await GetDevicesAsync(ct).ConfigureAwait(false);
        var d = list.FirstOrDefault(x => x.Serial == serial);
        if (d == null)
            throw list.Count == 0
                ? new PhoneCamException(ErrorKind.NoDevices, ErrorMessages.NoDevices)
                : new PhoneCamException(ErrorKind.DeviceNotFound, ErrorMessages.DeviceNotFound(serial));
        return d.State switch
        {
            AdbDeviceState.Device => d,
            AdbDeviceState.Unauthorized or AdbDeviceState.Authorizing => throw new PhoneCamException(ErrorKind.DeviceUnauthorized, d.StatusMessage),
            AdbDeviceState.Offline or AdbDeviceState.Connecting => throw new PhoneCamException(ErrorKind.DeviceOffline, d.StatusMessage),
            _ => throw new PhoneCamException(ErrorKind.AdbFailed, d.StatusMessage),
        };
    }

    /// <summary>
    /// <c>adb -s serial forward tcp:local tcp:remote</c>. Dla <paramref name="localPort"/> = 0 adb sam wybiera
    /// wolny port i go wypisuje. Zwraca użyty port lokalny.
    /// </summary>
    public async Task<int> ForwardAsync(string serial, int remotePort, int localPort = 0, CancellationToken ct = default)
    {
        await EnsureServerAsync(ct).ConfigureAwait(false);
        var r = await RunAsync(new[] { "-s", serial, "forward", $"tcp:{localPort}", $"tcp:{remotePort}" }, ct: ct).ConfigureAwait(false);
        if (r.ExitCode != 0) throw MapDeviceError(serial, r.CombinedOutput);
        if (localPort != 0) return localPort;
        foreach (var line in r.StdOut.Split('\n'))
            if (int.TryParse(line.Trim(), out var p) && p is > 0 and < 65536) return p;
        // Starsze adb nie wypisują portu dla tcp:0 – wybieramy port sami i powtarzamy.
        int chosen = GetFreeTcpPort();
        return await ForwardAsync(serial, remotePort, chosen, ct).ConfigureAwait(false);
    }

    /// <summary><c>adb -s serial forward --remove tcp:local</c>. Błędy są tylko logowane.</summary>
    public async Task RemoveForwardAsync(string serial, int localPort, CancellationToken ct = default)
    {
        try
        {
            var r = await RunAsync(new[] { "-s", serial, "forward", "--remove", $"tcp:{localPort}" }, ct: ct).ConfigureAwait(false);
            if (r.ExitCode != 0) Log.Debug(Tag, $"forward --remove tcp:{localPort}: {FirstLine(r.CombinedOutput)}");
        }
        catch (PhoneCamException ex)
        {
            Log.Debug(Tag, $"forward --remove tcp:{localPort} nieudane: {ex.Message}");
        }
    }

    /// <summary>Wolny port TCP na pętli zwrotnej (wybrany przez system).</summary>
    public static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    /// <summary>
    /// Włącza obserwowanie urządzeń (polling). Zwrócony obiekt wyłącza je przy Dispose – obserwacja trwa,
    /// dopóki jest choć jeden aktywny obserwator.
    /// </summary>
    public IDisposable WatchDevices()
    {
        lock (_watchGate)
        {
            if (_watchers++ == 0)
            {
                _watchCts = new CancellationTokenSource();
                var token = _watchCts.Token;
                _ = Task.Run(() => WatchLoopAsync(token));
            }
        }
        return new WatchHandle(this);
    }

    private void StopWatch()
    {
        lock (_watchGate)
        {
            if (_watchers == 0) return;
            if (--_watchers == 0)
            {
                _watchCts?.Cancel();
                _watchCts?.Dispose();
                _watchCts = null;
            }
        }
    }

    private async Task WatchLoopAsync(CancellationToken ct)
    {
        string? lastError = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await GetDevicesAsync(ct).ConfigureAwait(false);
                lastError = null;
            }
            catch (PhoneCamException ex) when (ex.Kind == ErrorKind.Cancelled) { break; }
            catch (Exception ex)
            {
                if (ex.Message != lastError) Log.Warn(Tag, $"Odczyt listy urządzeń nieudany: {ex.Message}");
                lastError = ex.Message;
                UpdateDevices(Array.Empty<AdbDevice>());
            }
            try { await Task.Delay(PollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Czeka, aż urządzenie będzie w stanie "device" (polling). Zwraca urządzenie.</summary>
    public async Task<AdbDevice> WaitForDeviceAsync(string serial, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                var list = await GetDevicesAsync(ct).ConfigureAwait(false);
                var d = list.FirstOrDefault(x => x.Serial == serial && x.IsReady);
                if (d != null) return d;
            }
            catch (PhoneCamException ex) when (ex.Kind != ErrorKind.Cancelled && ex.Kind != ErrorKind.AdbNotFound)
            {
                Log.Debug(Tag, $"Czekam na {serial}: {ex.Message}");
            }
            try { await Task.Delay(PollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw new PhoneCamException(ErrorKind.Cancelled, ErrorMessages.Cancelled); }
        }
    }

    private void UpdateDevices(IReadOnlyList<AdbDevice> list)
    {
        var key = string.Join("|", list.Select(d => $"{d.Serial}/{d.RawState}/{d.Model}"));
        Volatile.Write(ref _devices, list);
        bool changed;
        lock (_watchGate)
        {
            changed = key != _devicesKey;
            _devicesKey = key;
        }
        if (!changed) return;
        Log.Info(Tag, list.Count == 0 ? "Brak urządzeń adb" : "Urządzenia adb: " + string.Join(", ", list.Select(d => $"{d.DisplayName} [{d.RawState}]")));
        try { DevicesChanged?.Invoke(this, list); }
        catch (Exception ex) { Log.Error(Tag, "Błąd w obsłudze DevicesChanged", ex); }
    }

    internal static PhoneCamException MapDeviceError(string serial, string output)
    {
        var o = output.ToLowerInvariant();
        if (o.Contains("unauthorized")) return new PhoneCamException(ErrorKind.DeviceUnauthorized, ErrorMessages.DeviceUnauthorized);
        if (o.Contains("offline")) return new PhoneCamException(ErrorKind.DeviceOffline, ErrorMessages.DeviceOffline);
        if (o.Contains("no devices")) return new PhoneCamException(ErrorKind.NoDevices, ErrorMessages.NoDevices);
        if (o.Contains("not found")) return new PhoneCamException(ErrorKind.DeviceNotFound, ErrorMessages.DeviceNotFound(serial));
        if (o.Contains("cannot bind") || o.Contains("address already in use"))
            return new PhoneCamException(ErrorKind.AdbFailed, "Nie udało się zająć lokalnego portu do przekierowania. Spróbuj ponownie.");
        return new PhoneCamException(ErrorKind.AdbFailed, $"adb zwrócił błąd: {FirstLine(output)}");
    }

    private static string FirstLine(string s)
    {
        var line = s.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "(brak opisu)";
        return line.StartsWith("error: ", StringComparison.Ordinal) ? line[7..] : line;
    }

    public void Dispose()
    {
        lock (_watchGate)
        {
            _watchers = 0;
            _watchCts?.Cancel();
            _watchCts?.Dispose();
            _watchCts = null;
        }
        _serverLock.Dispose();
    }

    private sealed class WatchHandle : IDisposable
    {
        private AdbClient? _owner;
        public WatchHandle(AdbClient owner) => _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.StopWatch();
    }
}
