using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using PhoneCam.Core.Security;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

/// <summary>Telefon znaleziony w sieci lokalnej.</summary>
public sealed record DiscoveredPhone
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    public IPAddress Address { get; init; } = IPAddress.None;
    public int ControlPort { get; init; } = ProtocolConstants.ControlTlsPort;
    public int VideoPort { get; init; } = ProtocolConstants.VideoTlsPort;
    public bool Tls { get; init; } = true;
    /// <summary>Odcisk z ogłoszenia (hex) – tylko informacyjnie, prawdziwa weryfikacja idzie przez TLS.</summary>
    public string? Fingerprint { get; init; }
    public string? AppVersion { get; init; }
    public bool Busy { get; init; }
    /// <summary>Telefon jest na liście zaufanych (wg id i odcisku z ogłoszenia).</summary>
    public bool IsTrusted { get; init; }
    public DateTimeOffset LastSeen { get; init; }

    public string DisplayName => !string.IsNullOrWhiteSpace(Name) ? Name : !string.IsNullOrWhiteSpace(Model) ? Model : Id;
}

/// <summary>
/// Wykrywanie telefonów w LAN (PROTOCOL.md 4): broadcast <c>discover</c> na 255.255.255.255 i adres
/// broadcast każdej aktywnej karty IPv4, zbieranie odpowiedzi <c>announce</c> z deduplikacją po id.
/// Skan okresowy (<see cref="StartScanning"/>) działa, dopóki UI ma otwartą listę.
/// </summary>
public sealed class LanDiscovery : IDisposable
{
    private const string Tag = "Discovery";
    private readonly TrustStore? _trust;
    private readonly ConcurrentDictionary<string, DiscoveredPhone> _phones = new();
    private readonly object _scanGate = new();
    private CancellationTokenSource? _periodicCts;

    public LanDiscovery(TrustStore? trust = null) => _trust = trust;

    /// <summary>Port UDP telefonu (domyślnie 47102).</summary>
    public int Port { get; init; } = ProtocolConstants.DiscoveryUdpPort;

    /// <summary>Dodatkowe adresy, na które wysyłać zapytanie (np. ręcznie wpisany IP albo 127.0.0.1 w testach).</summary>
    public IReadOnlyList<IPAddress> ExtraTargets { get; init; } = Array.Empty<IPAddress>();

    /// <summary>Telefon znika z listy po tym czasie bez ogłoszenia.</summary>
    public TimeSpan ExpireAfter { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>Aktualna lista znalezionych telefonów.</summary>
    public IReadOnlyList<DiscoveredPhone> Phones => _phones.Values.OrderBy(p => p.DisplayName).ToList();

    /// <summary>Lista się zmieniła (nowy telefon, zmiana danych, wygaśnięcie). Wołane z wątku tła.</summary>
    public event EventHandler<IReadOnlyList<DiscoveredPhone>>? PhonesChanged;

    /// <summary>Pojedyncze ogłoszenie (również powtórne). Wołane z wątku tła.</summary>
    public event EventHandler<DiscoveredPhone>? PhoneAnnounced;

    /// <summary>
    /// Wysyła zapytania i zwraca strumień odpowiedzi przez <paramref name="duration"/> (bez duplikatów po id).
    /// Zapytanie jest powtarzane co 1 s (UDP może zgubić pakiet).
    /// </summary>
    public async IAsyncEnumerable<DiscoveredPhone> ScanAsync(TimeSpan duration, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<DiscoveredPhone>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(duration);
        var worker = Task.Run(() => RunScanAsync(channel.Writer, cts.Token));
        var seen = new HashSet<string>();
        try
        {
            await foreach (var p in ReadAllSafe(channel.Reader, ct).ConfigureAwait(false))
                if (seen.Add(p.Id)) yield return p;
        }
        finally
        {
            // Także gdy konsument przerwie wyliczanie wcześniej – zatrzymujemy wysyłanie.
            cts.Cancel();
            try { await worker.ConfigureAwait(false); }
            catch (Exception ex) { Log.Debug(Tag, $"Zakończenie skanu: {ex.Message}"); }
        }
    }

    private static async IAsyncEnumerable<DiscoveredPhone> ReadAllSafe(ChannelReader<DiscoveredPhone> reader, [EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            bool more;
            try { more = await reader.WaitToReadAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { yield break; }
            if (!more) yield break;
            while (reader.TryRead(out var p)) yield return p;
        }
    }

    /// <summary>Skan jednorazowy: zwraca wszystkie telefony, które odpowiedziały w czasie <paramref name="duration"/>.</summary>
    public async Task<IReadOnlyList<DiscoveredPhone>> ScanOnceAsync(TimeSpan duration, CancellationToken ct = default)
    {
        var list = new List<DiscoveredPhone>();
        await foreach (var p in ScanAsync(duration, ct).ConfigureAwait(false)) list.Add(p);
        return list;
    }

    /// <summary>Szuka konkretnego telefonu po id (np. po zmianie IP). Null, gdy nie odpowiedział w czasie.</summary>
    public async Task<DiscoveredPhone?> FindByIdAsync(string id, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await foreach (var p in ScanAsync(timeout, cts.Token).ConfigureAwait(false))
        {
            if (p.Id == id)
            {
                cts.Cancel();
                return p;
            }
        }
        return null;
    }

    /// <summary>Włącza skan okresowy co <paramref name="interval"/> (domyślnie 3 s). Wywołanie ponowne nic nie robi.</summary>
    public void StartScanning(TimeSpan? interval = null)
    {
        lock (_scanGate)
        {
            if (_periodicCts != null) return;
            _periodicCts = new CancellationTokenSource();
            var ct = _periodicCts.Token;
            var every = interval ?? TimeSpan.FromSeconds(3);
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await ScanOnceAsync(every, ct).ConfigureAwait(false);
                        ExpireOld();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warn(Tag, "Błąd skanowania sieci", ex);
                        try { await Task.Delay(every, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
                    }
                    catch (OperationCanceledException) { }
                }
            });
        }
    }

    public void StopScanning()
    {
        lock (_scanGate)
        {
            _periodicCts?.Cancel();
            _periodicCts?.Dispose();
            _periodicCts = null;
        }
    }

    public bool IsScanning { get { lock (_scanGate) return _periodicCts != null; } }

    private async Task RunScanAsync(ChannelWriter<DiscoveredPhone> writer, CancellationToken ct)
    {
        UdpClient udp;
        try
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Nie udało się otworzyć gniazda UDP do wykrywania", ex);
            writer.TryComplete();
            return;
        }
        using var udpScope = udp;
        var query = ProtocolJson.SerializeToUtf8(new DiscoverMessage());
        var receive = ReceiveLoopAsync(udp, writer, ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (var target in GetTargets())
                {
                    try { await udp.SendAsync(query, new IPEndPoint(target, Port), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (SocketException ex) { Log.Debug(Tag, $"Wysyłka discover na {target} nieudana: {ex.SocketErrorCode}"); }
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            udp.Close();
            try { await receive.ConfigureAwait(false); } catch { /* zamknięte gniazdo */ }
            writer.TryComplete();
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, ChannelWriter<DiscoveredPhone> writer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { continue; } // ICMP port unreachable
            catch (SocketException) { return; }

            var phone = ParseAnnounce(r.Buffer, r.RemoteEndPoint.Address);
            if (phone == null) continue;
            Upsert(phone);
            writer.TryWrite(phone);
        }
    }

    /// <summary>Parsuje ogłoszenie; null, gdy to nie jest poprawne <c>announce</c>.</summary>
    public DiscoveredPhone? ParseAnnounce(byte[] data, IPAddress from)
    {
        try
        {
            var a = JsonSerializer.Deserialize<AnnounceMessage>(data, ProtocolJson.Options);
            if (a == null || a.Type != MessageTypes.Announce || string.IsNullOrEmpty(a.Id)) return null;
            if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
            var trusted = _trust?.Get(a.Id);
            return new DiscoveredPhone
            {
                Id = a.Id,
                Name = a.Name,
                Model = a.Model,
                Address = from,
                ControlPort = a.ControlPort,
                VideoPort = a.VideoPort,
                Tls = a.Tls,
                Fingerprint = a.Fingerprint?.ToLowerInvariant(),
                AppVersion = a.AppVersion,
                Busy = a.Busy,
                IsTrusted = trusted != null && (a.Fingerprint == null ||
                            string.Equals(trusted.Fingerprint, a.Fingerprint, StringComparison.OrdinalIgnoreCase)),
                LastSeen = DateTimeOffset.Now,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Upsert(DiscoveredPhone phone)
    {
        bool changed = true;
        _phones.AddOrUpdate(phone.Id, phone, (_, old) =>
        {
            changed = old with { LastSeen = phone.LastSeen } != phone;
            return phone;
        });
        try { PhoneAnnounced?.Invoke(this, phone); } catch (Exception ex) { Log.Error(Tag, "Błąd w obsłudze PhoneAnnounced", ex); }
        if (changed)
        {
            Log.Debug(Tag, $"Telefon {phone.DisplayName} ({phone.Id}) pod {phone.Address}:{phone.ControlPort}");
            RaiseChanged();
        }
    }

    private void ExpireOld()
    {
        var limit = DateTimeOffset.Now - ExpireAfter;
        bool removed = false;
        foreach (var (id, p) in _phones)
            if (p.LastSeen < limit && _phones.TryRemove(id, out _)) removed = true;
        if (removed) RaiseChanged();
    }

    /// <summary>Czyści listę (np. przy ponownym otwarciu okna wyszukiwania).</summary>
    public void Clear()
    {
        _phones.Clear();
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try { PhonesChanged?.Invoke(this, Phones); }
        catch (Exception ex) { Log.Error(Tag, "Błąd w obsłudze PhonesChanged", ex); }
    }

    /// <summary>255.255.255.255, adresy broadcast aktywnych kart IPv4 i <see cref="ExtraTargets"/>.</summary>
    public IReadOnlyList<IPAddress> GetTargets()
    {
        var set = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var t in ExtraTargets) set.Add(t);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); } catch { continue; }
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    var bc = GetBroadcast(ua.Address, ua.IPv4Mask);
                    if (bc != null) set.Add(bc);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Nie udało się odczytać kart sieciowych", ex);
        }
        return set.ToList();
    }

    /// <summary>Adres broadcast podsieci: ip | ~maska. Null dla adresów link-local i maski /32.</summary>
    public static IPAddress? GetBroadcast(IPAddress ip, IPAddress mask)
    {
        var a = ip.GetAddressBytes();
        var m = mask.GetAddressBytes();
        if (a.Length != 4 || m.Length != 4) return null;
        if (a[0] == 169 && a[1] == 254) return null;
        if (m.All(b => b == 255)) return null;
        var r = new byte[4];
        for (int i = 0; i < 4; i++) r[i] = (byte)(a[i] | ~m[i]);
        return new IPAddress(r);
    }

    public void Dispose() => StopScanning();
}
