using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Security;

/// <summary>
/// Tożsamość tego PC: samopodpisany certyfikat EC P-256 (certyfikat klienta TLS) i stały identyfikator
/// instalacji. Pliki w %APPDATA%\PhoneCam: identity.pfx, identity.key (hasło do PFX chronione DPAPI,
/// CurrentUser) i installation.id. Bezpieczna wątkowo.
/// </summary>
public sealed class IdentityStore : IDisposable
{
    private const string Tag = "Identity";
    private static readonly byte[] DpapiEntropy = "PhoneCam.Identity.v1"u8.ToArray();

    private readonly object _gate = new();
    private X509Certificate2? _certificate;
    private byte[]? _fingerprint;
    private string? _installId;

    public IdentityStore(string? directory = null)
    {
        Directory = directory ?? DefaultDirectory;
    }

    public static string DefaultDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneCam");

    public string Directory { get; }
    public string PfxPath => Path.Combine(Directory, "identity.pfx");
    public string KeyPath => Path.Combine(Directory, "identity.key");
    public string InstallIdPath => Path.Combine(Directory, "installation.id");

    /// <summary>Nazwa komputera wysyłana w hello (client.name).</summary>
    public string ClientName { get; set; } = Environment.MachineName;

    /// <summary>Certyfikat z kluczem prywatnym, gotowy do użycia jako certyfikat klienta w SslStream.</summary>
    public X509Certificate2 Certificate
    {
        get { lock (_gate) { EnsureLoaded(); return _certificate!; } }
    }

    /// <summary>SHA-256 z DER certyfikatu (fp_pc z PROTOCOL.md 2.6).</summary>
    public byte[] Fingerprint
    {
        get { lock (_gate) { EnsureLoaded(); return (byte[])_fingerprint!.Clone(); } }
    }

    public string FingerprintHex => PairingCrypto.ToHex(Fingerprint);

    /// <summary>Stały identyfikator instalacji (client.id w hello).</summary>
    public string InstallId
    {
        get
        {
            lock (_gate)
            {
                if (_installId != null) return _installId;
                System.IO.Directory.CreateDirectory(Directory);
                try
                {
                    if (File.Exists(InstallIdPath))
                    {
                        var text = File.ReadAllText(InstallIdPath).Trim();
                        if (Guid.TryParse(text, out var g)) return _installId = g.ToString();
                    }
                }
                catch (Exception ex) { Log.Warn(Tag, "Nie udało się odczytać identyfikatora instalacji", ex); }
                _installId = Guid.NewGuid().ToString();
                AtomicFile.WriteAllText(InstallIdPath, _installId);
                return _installId;
            }
        }
    }

    /// <summary>Informacje o kliencie do wiadomości hello.</summary>
    public ClientInfo CreateClientInfo(string appVersion) => new()
    {
        Name = ClientName,
        AppVersion = appVersion,
        Platform = "windows",
        Id = InstallId,
    };

    /// <summary>
    /// Tworzy nową tożsamość (nowy klucz). Wszystkie telefony będą wymagały ponownego parowania.
    /// </summary>
    public void Regenerate()
    {
        lock (_gate)
        {
            _certificate?.Dispose();
            _certificate = null;
            _fingerprint = null;
            Create();
        }
    }

    private void EnsureLoaded()
    {
        if (_certificate != null) return;
        System.IO.Directory.CreateDirectory(Directory);
        if (File.Exists(PfxPath) && File.Exists(KeyPath))
        {
            try
            {
                var password = UnprotectPassword(File.ReadAllBytes(KeyPath));
                SetCertificate(LoadPfx(File.ReadAllBytes(PfxPath), password));
                Log.Info(Tag, $"Wczytano certyfikat PC, odcisk {PairingCrypto.ToDisplay(_fingerprint)}");
                return;
            }
            catch (Exception ex)
            {
                Log.Error(Tag, "Certyfikat PC jest uszkodzony albo nie da się go odszyfrować – tworzę nowy (telefony będą wymagały ponownego parowania)", ex);
                Backup(PfxPath);
                Backup(KeyPath);
            }
        }
        Create();
    }

    private void Create()
    {
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var generated = CreateSelfSigned($"PhoneCam PC {InstallId}");
        var pfx = generated.Export(X509ContentType.Pfx, password);
        AtomicFile.WriteAllBytes(KeyPath, ProtectPassword(password));
        AtomicFile.WriteAllBytes(PfxPath, pfx);
        SetCertificate(LoadPfx(pfx, password));
        Log.Info(Tag, $"Utworzono nowy certyfikat PC, odcisk {PairingCrypto.ToDisplay(_fingerprint)}");
    }

    private void SetCertificate(X509Certificate2 cert)
    {
        _certificate = cert;
        _fingerprint = PairingCrypto.Fingerprint(cert.RawData);
    }

    /// <summary>Tworzy samopodpisany certyfikat EC P-256 (ważny 20 lat) do TLS (klient i serwer).</summary>
    public static X509Certificate2 CreateSelfSigned(string commonName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(new X500DistinguishedName($"CN={commonName}"), key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid("1.3.6.1.5.5.7.3.2"), // clientAuth
            new Oid("1.3.6.1.5.5.7.3.1"), // serverAuth
        }, false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        return req.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
    }

    /// <summary>
    /// Wczytuje PFX tak, żeby SChannel (SslStream) mógł użyć klucza: klucz nie może być "ephemeral".
    /// UserKeySet bez PersistKeySet tworzy tymczasowy kontener klucza w profilu użytkownika, który
    /// .NET usuwa przy Dispose certyfikatu – nie zostawia śmieci w magazynie kluczy.
    /// </summary>
    public static X509Certificate2 LoadPfx(byte[] pfx, string password) =>
        new(pfx, password, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);

    /// <summary>Zamienia świeżo wygenerowany certyfikat (klucz ephemeral) na taki, którego przyjmie SslStream.</summary>
    public static X509Certificate2 MakeTlsUsable(X509Certificate2 cert)
    {
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        return LoadPfx(cert.Export(X509ContentType.Pfx, password), password);
    }

    private static byte[] ProtectPassword(string password) =>
        ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(password), DpapiEntropy, DataProtectionScope.CurrentUser);

    private static string UnprotectPassword(byte[] data) =>
        System.Text.Encoding.UTF8.GetString(ProtectedData.Unprotect(data, DpapiEntropy, DataProtectionScope.CurrentUser));

    private static void Backup(string path)
    {
        try
        {
            if (File.Exists(path)) File.Move(path, path + $".broken-{DateTime.Now:yyyyMMddHHmmss}", true);
        }
        catch (Exception ex) { Log.Warn(Tag, $"Nie udało się zarchiwizować {path}", ex); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _certificate?.Dispose();
            _certificate = null;
        }
    }
}
