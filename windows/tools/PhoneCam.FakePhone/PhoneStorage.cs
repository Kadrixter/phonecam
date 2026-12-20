using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhoneCam.Core.Security;
using PhoneCam.Protocol;

namespace PhoneCam.FakePhone;

/// <summary>
/// Tożsamość udawanego telefonu: stały id instalacji i samopodpisany certyfikat EC P-256
/// (CN=PhoneCam &lt;id&gt;, jak na Androidzie), zapamiętane w katalogu danych narzędzia, żeby PC
/// po restarcie narzędzia rozpoznawał telefon jako zaufany. Hasło do PFX chronione DPAPI.
/// </summary>
internal sealed class PhoneIdentity : IDisposable
{
    private static readonly byte[] DpapiEntropy = "PhoneCam.FakePhone.v1"u8.ToArray();

    private PhoneIdentity(string phoneId, X509Certificate2 cert)
    {
        PhoneId = phoneId;
        Certificate = cert;
        Fingerprint = PairingCrypto.Fingerprint(cert.RawData);
    }

    public string PhoneId { get; }
    public X509Certificate2 Certificate { get; }
    public byte[] Fingerprint { get; }
    public string FingerprintHex => PairingCrypto.ToHex(Fingerprint);

    public static PhoneIdentity LoadOrCreate(string dir, out bool created)
    {
        Directory.CreateDirectory(dir);
        var idPath = Path.Combine(dir, "phone.id");
        var pfxPath = Path.Combine(dir, "phone.pfx");
        var keyPath = Path.Combine(dir, "phone.key");

        string id;
        if (File.Exists(idPath) && Guid.TryParse(File.ReadAllText(idPath).Trim(), out var g)) id = g.ToString();
        else
        {
            id = Guid.NewGuid().ToString();
            AtomicFile.WriteAllText(idPath, id);
        }

        if (File.Exists(pfxPath) && File.Exists(keyPath))
        {
            try
            {
                var password = System.Text.Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(File.ReadAllBytes(keyPath), DpapiEntropy, DataProtectionScope.CurrentUser));
                created = false;
                return new PhoneIdentity(id, IdentityStore.LoadPfx(File.ReadAllBytes(pfxPath), password));
            }
            catch (Exception ex)
            {
                Out.Warn($"Zapisany certyfikat telefonu jest nieczytelny ({ex.Message}) – tworzę nowy, PC będzie wymagał ponownego parowania.");
            }
        }

        var pwd = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var generated = IdentityStore.CreateSelfSigned($"PhoneCam {id}");
        var pfx = generated.Export(X509ContentType.Pfx, pwd);
        AtomicFile.WriteAllBytes(keyPath, ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(pwd), DpapiEntropy, DataProtectionScope.CurrentUser));
        AtomicFile.WriteAllBytes(pfxPath, pfx);
        created = true;
        return new PhoneIdentity(id, IdentityStore.LoadPfx(pfx, pwd));
    }

    public void Dispose() => Certificate.Dispose();
}

/// <summary>Zaufany (sparowany) komputer.</summary>
internal sealed record TrustedClient
{
    /// <summary>SHA-256 certyfikatu PC, hex małymi literami.</summary>
    public string Fingerprint { get; init; } = "";
    public string Name { get; init; } = "";
    public string Id { get; init; } = "";
    public DateTimeOffset PairedAt { get; init; }
    public DateTimeOffset? LastConnectedAt { get; init; }
}

/// <summary>Lista zaufanych komputerów w pliku trusted-clients.json (przeżywa restart narzędzia). Bezpieczna wątkowo.</summary>
internal sealed class TrustedClients
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, TrustedClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public TrustedClients(string dir)
    {
        FilePath = Path.Combine(dir, "trusted-clients.json");
        try
        {
            if (File.Exists(FilePath))
                foreach (var c in JsonSerializer.Deserialize<List<TrustedClient>>(File.ReadAllText(FilePath), JsonOptions) ?? new())
                    if (!string.IsNullOrEmpty(c.Fingerprint)) _clients[c.Fingerprint] = c;
        }
        catch (Exception ex)
        {
            Out.Warn($"Nie udało się wczytać listy zaufanych komputerów ({ex.Message}) – zaczynam od pustej.");
        }
    }

    public string FilePath { get; }

    public int Count { get { lock (_gate) return _clients.Count; } }

    public TrustedClient? Get(string fpHex)
    {
        lock (_gate) return _clients.TryGetValue(fpHex, out var c) ? c : null;
    }

    public IReadOnlyList<TrustedClient> List()
    {
        lock (_gate) return _clients.Values.OrderBy(c => c.Name).ToList();
    }

    public void Add(string fpHex, ClientInfo client)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.Now;
            _clients[fpHex] = new TrustedClient { Fingerprint = fpHex.ToLowerInvariant(), Name = client.Name, Id = client.Id, PairedAt = now, LastConnectedAt = now };
            SaveLocked();
        }
    }

    public void MarkConnected(string fpHex, ClientInfo client)
    {
        lock (_gate)
        {
            if (!_clients.TryGetValue(fpHex, out var c)) return;
            _clients[fpHex] = c with { Name = string.IsNullOrEmpty(client.Name) ? c.Name : client.Name, LastConnectedAt = DateTimeOffset.Now };
            SaveLocked();
        }
    }

    public bool Remove(string fpHex)
    {
        lock (_gate)
        {
            if (!_clients.Remove(fpHex)) return false;
            SaveLocked();
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _clients.Clear();
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        try
        {
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(_clients.Values.ToList(), JsonOptions));
        }
        catch (Exception ex)
        {
            Out.Warn($"Nie udało się zapisać listy zaufanych komputerów: {ex.Message}");
        }
    }
}
