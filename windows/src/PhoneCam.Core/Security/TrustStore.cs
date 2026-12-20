using System.Text.Json;
using System.Text.Json.Serialization;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Security;

/// <summary>Zaufany (sparowany) telefon.</summary>
public sealed record TrustedPhone
{
    /// <summary>Identyfikator instalacji aplikacji na telefonie (server.id).</summary>
    public string Id { get; init; } = "";
    /// <summary>Nazwa wyświetlana – użytkownik może ją zmienić.</summary>
    public string Name { get; init; } = "";
    /// <summary>Nazwa zgłoszona przez telefon przy parowaniu.</summary>
    public string DeviceName { get; init; } = "";
    public string Model { get; init; } = "";
    /// <summary>SHA-256 certyfikatu telefonu, hex małymi literami.</summary>
    public string Fingerprint { get; init; } = "";
    public DateTimeOffset PairedAt { get; init; }
    public DateTimeOffset? LastConnectedAt { get; init; }
}

/// <summary>
/// Lista zaufanych telefonów w %APPDATA%\PhoneCam\trusted.json. Bezpieczna wątkowo,
/// zapis przez plik tymczasowy + podmianę. Zdarzenie <see cref="Changed"/> wołane po każdej zmianie
/// (z wątku, który zmianę wykonał).
/// </summary>
public sealed class TrustStore
{
    private const string Tag = "TrustStore";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, TrustedPhone> _phones = new(StringComparer.Ordinal);

    public TrustStore(string? path = null)
    {
        FilePath = path ?? Path.Combine(IdentityStore.DefaultDirectory, "trusted.json");
        Load();
    }

    public string FilePath { get; }

    public event EventHandler? Changed;

    /// <summary>Kopia listy, posortowana po nazwie.</summary>
    public IReadOnlyList<TrustedPhone> List()
    {
        lock (_gate) return _phones.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public TrustedPhone? Get(string id)
    {
        lock (_gate) return _phones.TryGetValue(id, out var p) ? p : null;
    }

    public TrustedPhone? GetByFingerprint(string fingerprintHex)
    {
        lock (_gate) return _phones.Values.FirstOrDefault(p => string.Equals(p.Fingerprint, fingerprintHex, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsTrusted(string id, string fingerprintHex)
    {
        var p = Get(id);
        return p != null && string.Equals(p.Fingerprint, fingerprintHex, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Dodaje telefon po udanym parowaniu albo aktualizuje odcisk. Nazwa nadana przez użytkownika jest zachowywana.
    /// </summary>
    public TrustedPhone AddOrUpdate(ServerInfo server, string fingerprintHex)
    {
        TrustedPhone phone;
        lock (_gate)
        {
            var now = DateTimeOffset.Now;
            _phones.TryGetValue(server.Id, out var existing);
            phone = new TrustedPhone
            {
                Id = server.Id,
                Name = existing?.Name is { Length: > 0 } n ? n : server.DisplayName,
                DeviceName = server.DisplayName,
                Model = server.Model,
                Fingerprint = fingerprintHex.ToLowerInvariant(),
                PairedAt = now,
                LastConnectedAt = now,
            };
            _phones[server.Id] = phone;
            SaveLocked();
        }
        Log.Info(Tag, $"Zapisano zaufany telefon {phone.Name} ({phone.Id})");
        RaiseChanged();
        return phone;
    }

    /// <summary>Aktualizuje datę ostatniego połączenia (i nazwę urządzenia zgłoszoną przez telefon).</summary>
    public void MarkConnected(string id, ServerInfo? server = null)
    {
        lock (_gate)
        {
            if (!_phones.TryGetValue(id, out var p)) return;
            _phones[id] = p with
            {
                LastConnectedAt = DateTimeOffset.Now,
                DeviceName = server?.DisplayName ?? p.DeviceName,
                Model = server?.Model is { Length: > 0 } m ? m : p.Model,
            };
            SaveLocked();
        }
        RaiseChanged();
    }

    /// <summary>Zmienia nazwę wyświetlaną. Zwraca false, gdy telefonu nie ma na liście.</summary>
    public bool Rename(string id, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0) throw new ArgumentException("Nazwa nie może być pusta.", nameof(newName));
        lock (_gate)
        {
            if (!_phones.TryGetValue(id, out var p)) return false;
            _phones[id] = p with { Name = newName };
            SaveLocked();
        }
        RaiseChanged();
        return true;
    }

    /// <summary>Usuwa telefon (odwołuje zaufanie). Zwraca false, gdy go nie było.</summary>
    public bool Remove(string id)
    {
        lock (_gate)
        {
            if (!_phones.Remove(id)) return false;
            SaveLocked();
        }
        Log.Info(Tag, $"Usunięto zaufany telefon {id}");
        RaiseChanged();
        return true;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var file = JsonSerializer.Deserialize<TrustFile>(File.ReadAllBytes(FilePath), JsonOptions);
            foreach (var p in file?.Phones ?? new List<TrustedPhone>())
                if (!string.IsNullOrEmpty(p.Id) && !string.IsNullOrEmpty(p.Fingerprint))
                    _phones[p.Id] = p;
        }
        catch (Exception ex)
        {
            Log.Error(Tag, $"Nie udało się wczytać {FilePath} – zaczynam z pustą listą (stary plik zachowany jako .broken)", ex);
            try { File.Copy(FilePath, FilePath + ".broken", true); } catch { /* best-effort */ }
        }
    }

    private void SaveLocked()
    {
        try
        {
            var file = new TrustFile { Phones = _phones.Values.OrderBy(p => p.PairedAt).ToList() };
            AtomicFile.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Error(Tag, $"Nie udało się zapisać {FilePath}", ex);
        }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Log.Error(Tag, "Błąd w obsłudze zdarzenia Changed", ex); }
    }

    private sealed class TrustFile
    {
        public int Version { get; set; } = 1;
        public List<TrustedPhone> Phones { get; set; } = new();
    }
}
