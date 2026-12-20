using System.Text.Json.Nodes;
using PhoneCam.Core.Settings;
using PhoneCam.Core.Tests.Fakes;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Core.Tests;

public class SettingsTests
{
    private static AppSettings Sample()
    {
        var s = new AppSettings();
        s.Connection.LastMethod = "lan";
        s.Connection.LastLanHost = "192.168.1.50";
        s.Connection.LastPhoneId = "abc123";
        s.Connection.AutoConnect = true;
        s.LastParams = new StreamParams { Width = 1280, Height = 720, Bitrate = 4_000_000, Codec = Codecs.H265, Zoom = 2.5, Torch = true };
        s.CustomPresets.Add(new CustomPreset { Name = "Mój 900p", Width = 1600, Height = 900, Fps = 30, Bitrate = 6_000_000, Codec = "h264" });
        s.Abr.AllowModeChanges = false;
        s.Outputs.VirtualCamera.Enabled = true;
        s.Outputs.Ndi.SourceName = "Biurko";
        s.Outputs.Rtsp.Enabled = true;
        s.Outputs.Rtsp.AuthMode = RtspSettings.AuthDigest;
        s.Outputs.Rtsp.Username = "jan";
        s.Outputs.Rtsp.Password = "tajne-haslo-ŻÓŁĆ-123";
        s.Outputs.Srt.Mode = SrtSettings.ModeCaller;
        s.Outputs.Srt.Host = "10.0.0.2";
        s.Outputs.Srt.Passphrase = "srt-fraza-1234567";
        s.Monitor.Volume = 0.35;
        s.Hotkeys.Bindings[HotkeyActions.Torch] = "Ctrl+Shift+T";
        s.Hotkeys.Bindings[HotkeyActions.MuteMic] = "";
        s.General.LogLevel = "Debug";
        s.General.CloseToTray = false;
        s.Window = new WindowPlacement { Left = 10, Top = 20, Width = 1200, Height = 800, Maximized = true };
        return s;
    }

    [Fact]
    public void MissingFile_GivesDefaults_WithoutError()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.File("settings.json"));
        var s = store.Load();
        Assert.Null(store.LastLoadError);
        Assert.Equal(AppSettings.CurrentSchemaVersion, s.SchemaVersion);
        Assert.Equal(47100, s.Connection.LastLanControlPort);
        Assert.True(s.Connection.AutoReconnect);
        Assert.Equal("Ctrl+Alt+C", s.Hotkeys.Get(HotkeyActions.SwitchCamera));
        Assert.False(File.Exists(store.Path));
    }

    [Fact]
    public void RoundTrip_PreservesValues()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.File("settings.json"));
        var original = Sample();
        Assert.True(store.TrySave(original, out var error), error);
        Assert.Null(error);

        var loaded = new SettingsStore(store.Path).Load();
        Assert.Equal("lan", loaded.Connection.LastMethod);
        Assert.Equal("192.168.1.50", loaded.Connection.LastLanHost);
        Assert.True(loaded.Connection.AutoConnect);
        Assert.Equal(original.LastParams, loaded.LastParams);
        var preset = Assert.Single(loaded.CustomPresets);
        Assert.Equal("Mój 900p", preset.Name);
        Assert.Equal(6_000_000, preset.Bitrate);
        Assert.False(loaded.Abr.AllowModeChanges);
        Assert.True(loaded.Outputs.VirtualCamera.Enabled);
        Assert.Equal("Biurko", loaded.Outputs.Ndi.SourceName);
        Assert.Equal("digest", loaded.Outputs.Rtsp.AuthMode);
        Assert.Equal("tajne-haslo-ŻÓŁĆ-123", loaded.Outputs.Rtsp.Password);
        Assert.Equal("caller", loaded.Outputs.Srt.Mode);
        Assert.Equal("srt-fraza-1234567", loaded.Outputs.Srt.Passphrase);
        Assert.Equal(0.35, loaded.Monitor.Volume);
        Assert.Equal("Ctrl+Shift+T", loaded.Hotkeys.Get(HotkeyActions.Torch));
        Assert.Equal("", loaded.Hotkeys.Get(HotkeyActions.MuteMic));
        Assert.Equal("Debug", loaded.General.LogLevel);
        Assert.Equal(LogLevel.Debug, loaded.General.ParsedLogLevel());
        Assert.False(loaded.General.CloseToTray);
        Assert.NotNull(loaded.Window);
        Assert.Equal(1200, loaded.Window!.Width);
        Assert.True(loaded.Window.Maximized);

        // Plik: camelCase, wcięcia, bez nulli.
        var text = File.ReadAllText(store.Path);
        Assert.Contains("\"schemaVersion\": 1", text);
        Assert.Contains("\"lastLanControlPort\"", text);
        Assert.DoesNotContain("null", text);
    }

    [Fact]
    public void Secrets_AreEncryptedInFile()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.File("settings.json"));
        Assert.True(store.TrySave(Sample(), out _));
        var text = File.ReadAllText(store.Path);
        Assert.DoesNotContain("tajne-haslo", text);
        Assert.DoesNotContain("srt-fraza", text);
        var root = JsonNode.Parse(text)!;
        Assert.StartsWith("dpapi:", root["outputs"]!["rtsp"]!["password"]!.GetValue<string>());
        Assert.StartsWith("dpapi:", root["outputs"]!["srt"]!["passphrase"]!.GetValue<string>());
        // Pusta fraza nie jest szyfrowana.
        var s = Sample();
        s.Outputs.Srt.Passphrase = "";
        Assert.True(store.TrySave(s, out _));
        Assert.Equal("", JsonNode.Parse(File.ReadAllText(store.Path))!["outputs"]!["srt"]!["passphrase"]!.GetValue<string>());
    }

    [Fact]
    public void PlainTextSecrets_AreAccepted_AndBrokenCipherIsCleared()
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, """
            { "schemaVersion": 1, "outputs": { "rtsp": { "password": "jawne" }, "srt": { "passphrase": "dpapi:AAAA" } } }
            """);
        var store = new SettingsStore(path);
        var s = store.Load();
        Assert.Null(store.LastLoadError);
        Assert.Equal("jawne", s.Outputs.Rtsp.Password);
        Assert.Equal("", s.Outputs.Srt.Passphrase);
    }

    [Theory]
    [InlineData("{ to nie jest json")]
    [InlineData("")]
    [InlineData("[1, 2, 3]")]
    [InlineData("{ \"connection\": { \"lastLanControlPort\": \"abc\" } }")]
    public void CorruptedFile_IsBackedUp_AndDefaultsReturned(string content)
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, content);
        var store = new SettingsStore(path);
        var s = store.Load();

        Assert.NotNull(store.LastLoadError);
        Assert.Contains("uszkodzony", store.LastLoadError);
        Assert.Equal(47100, s.Connection.LastLanControlPort);
        var backup = Assert.Single(Directory.GetFiles(dir.Path, "settings.json.bad-*"));
        Assert.Matches(@"settings\.json\.bad-\d{8}-\d{6}$", backup);
        Assert.Equal(content, File.ReadAllText(backup));

        // Kolejne wczytanie tego samego pliku nie nadpisuje poprzedniej kopii.
        store.Load();
        Assert.Equal(2, Directory.GetFiles(dir.Path, "settings.json.bad-*").Length);

        // Udany zapis kasuje stan błędu przy następnym odczycie.
        Assert.True(store.TrySave(s, out _));
        store.Load();
        Assert.Null(store.LastLoadError);
    }

    [Fact]
    public void Migration_FromMissingSchemaVersion()
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, """
            {
              // stary plik bez numeru wersji
              "connection": { "lastMethod": "LAN", "lastLanHost": "192.168.0.7" },
              "general": { "closeToTray": false },
              "outputs": null,
            }
            """);
        var store = new SettingsStore(path);
        var s = store.Load();
        Assert.Null(store.LastLoadError);
        Assert.Equal(1, s.SchemaVersion);
        Assert.Equal("lan", s.Connection.LastMethod);
        Assert.Equal("192.168.0.7", s.Connection.LastLanHost);
        Assert.False(s.General.CloseToTray);
        Assert.NotNull(s.Outputs.Rtsp);
        Assert.Equal(8554, s.Outputs.Rtsp.Port);
    }

    [Fact]
    public void Migration_OnJsonTree()
    {
        var root = new JsonObject { ["general"] = new JsonObject { ["autostart"] = true } };
        Assert.Equal(0, SettingsMigrations.Migrate(root));
        Assert.Equal(AppSettings.CurrentSchemaVersion, root["schemaVersion"]!.GetValue<int>());

        var current = new JsonObject { ["schemaVersion"] = "1" };
        Assert.Equal(1, SettingsMigrations.ReadVersion(current));
        Assert.Equal(0, SettingsMigrations.ReadVersion(new JsonObject { ["schemaVersion"] = "x" }));
    }

    [Fact]
    public void NewerSchemaVersion_LoadsKnownFields()
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, """{ "schemaVersion": 99, "monitor": { "volume": 0.5 }, "futureSection": { "x": 1 } }""");
        var store = new SettingsStore(path);
        var s = store.Load();
        Assert.Null(store.LastLoadError);
        Assert.Equal(99, s.SchemaVersion);
        Assert.Equal(0.5, s.Monitor.Volume);
    }

    [Fact]
    public void Normalize_FixesOutOfRangeValues()
    {
        var s = new AppSettings
        {
            SchemaVersion = 0,
            Connection = null!,
            Outputs = new OutputSettings { Ndi = null! },
            Window = new WindowPlacement { Width = 0, Height = 600 },
        };
        s.Monitor.Volume = 3;
        s.Monitor.DeviceId = "  ";
        s.Outputs.VirtualCamera.Name = "  ";
        s.Outputs.Rtsp.Port = 0;
        s.Outputs.Rtsp.Path = "/live/";
        s.Outputs.Rtsp.AuthMode = "BASIC";
        s.Outputs.Rtsp.Password = null!;
        s.Outputs.Srt.Port = 70000;
        s.Outputs.Srt.LatencyMs = 5;
        s.Outputs.Srt.Mode = "rendezvous";
        s.General.LogLevel = "warn";
        s.Hotkeys.Bindings = new Dictionary<string, string>
        {
            [HotkeyActions.SwitchCamera] = "alt+ctrl+k",
            [HotkeyActions.ZoomIn] = "Ctrl+Alt+",
            [HotkeyActions.Torch] = "",
            ["nieznana"] = "Ctrl+X",
        };
        s.CustomPresets = new List<CustomPreset>
        {
            new() { Name = " A ", Width = 1280, Height = 720, Fps = 30, Bitrate = 3_000_000, Codec = "H265" },
            new() { Name = "a", Width = 640, Height = 480, Fps = 30, Bitrate = 1_000_000 },
            new() { Name = "", Width = 640, Height = 480, Fps = 30, Bitrate = 1_000_000 },
            new() { Name = "Zły", Width = 0, Height = 480, Fps = 30, Bitrate = 1_000_000 },
            new() { Name = "B", Width = 640, Height = 480, Fps = 30, Bitrate = 1_000_000, Codec = "vp9" },
        };
        s.LastParams = new StreamParams();

        s.Normalize();

        Assert.Equal(1, s.SchemaVersion);
        Assert.NotNull(s.Connection);
        Assert.Equal("PhoneCam", s.Outputs.Ndi.SourceName);
        Assert.Null(s.Window);
        Assert.Equal(1.0, s.Monitor.Volume);
        Assert.Null(s.Monitor.DeviceId);
        Assert.Equal("PhoneCam", s.Outputs.VirtualCamera.Name);
        Assert.Equal(8554, s.Outputs.Rtsp.Port);
        Assert.Equal("live", s.Outputs.Rtsp.Path);
        Assert.Equal("basic", s.Outputs.Rtsp.AuthMode);
        Assert.Equal("", s.Outputs.Rtsp.Password);
        Assert.Equal(9000, s.Outputs.Srt.Port);
        Assert.Equal(20, s.Outputs.Srt.LatencyMs);
        Assert.Equal("listener", s.Outputs.Srt.Mode);
        Assert.Equal("Warn", s.General.LogLevel);
        Assert.Equal("Ctrl+Alt+K", s.Hotkeys.Get(HotkeyActions.SwitchCamera));
        Assert.Equal("Ctrl+Alt+OemPlus", s.Hotkeys.Get(HotkeyActions.ZoomIn));
        Assert.Equal("", s.Hotkeys.Get(HotkeyActions.Torch));
        Assert.Equal("Ctrl+Alt+M", s.Hotkeys.Get(HotkeyActions.MuteMic));
        Assert.False(s.Hotkeys.Bindings.ContainsKey("nieznana"));
        Assert.Equal(new[] { "A", "B" }, s.CustomPresets.Select(p => p.Name));
        Assert.Equal("h265", s.CustomPresets[0].Codec);
        Assert.Null(s.CustomPresets[1].Codec);
        Assert.Null(s.LastParams);

        s.Outputs.Srt.LatencyMs = 99_999;
        s.Monitor.Volume = double.NaN;
        s.Normalize();
        Assert.Equal(8000, s.Outputs.Srt.LatencyMs);
        Assert.Equal(1.0, s.Monitor.Volume);
    }

    [Fact]
    public void NullSectionsInFile_BecomeDefaults()
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "outputs": { "rtsp": null }, "hotkeys": { "bindings": null }, "customPresets": null }""");
        var s = new SettingsStore(path).Load();
        Assert.Equal(8554, s.Outputs.Rtsp.Port);
        Assert.Equal("Ctrl+Alt+S", s.Hotkeys.Get(HotkeyActions.StartStop));
        Assert.Empty(s.CustomPresets);
    }

    [Fact]
    public void Clone_IsDeep()
    {
        var s = Sample();
        var c = s.Clone();
        c.CustomPresets[0].Name = "Zmieniony";
        c.Outputs.Rtsp.Port = 1234;
        c.Hotkeys.Bindings[HotkeyActions.Torch] = "F5";
        Assert.Equal("Mój 900p", s.CustomPresets[0].Name);
        Assert.Equal(8554, s.Outputs.Rtsp.Port);
        Assert.Equal("Ctrl+Shift+T", s.Hotkeys.Get(HotkeyActions.Torch));
        Assert.Equal(s.LastParams, c.LastParams);
        Assert.Equal("tajne-haslo-ŻÓŁĆ-123", c.Outputs.Rtsp.Password);
    }

    [Fact]
    public void TrySave_ToInvalidPath_ReturnsError()
    {
        using var dir = new TempDir();
        var blocker = dir.File("plik");
        File.WriteAllText(blocker, "x");
        var store = new SettingsStore(Path.Combine(blocker, "settings.json"));
        Assert.False(store.TrySave(new AppSettings(), out var error));
        Assert.False(string.IsNullOrEmpty(error));
        Assert.StartsWith("Nie udało się zapisać ustawień", error);
    }

    [Fact]
    public void ConcurrentSaves_AreSafe()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.File("settings.json"));
        Parallel.For(0, 20, i =>
        {
            var s = new AppSettings();
            s.Connection.LastLanControlPort = 1000 + i;
            Assert.True(store.TrySave(s, out var e), e);
        });
        var loaded = store.Load();
        Assert.Null(store.LastLoadError);
        Assert.InRange(loaded.Connection.LastLanControlPort, 1000, 1019);
    }

    [Fact]
    public void DefaultPath_IsInAppData()
    {
        Assert.EndsWith(Path.Combine("PhoneCam", "settings.json"), SettingsStore.DefaultPath);
        Assert.Equal(SettingsStore.DefaultPath, new SettingsStore().Path);
    }

    [Theory]
    [InlineData("ctrl+alt+c", true, "Ctrl+Alt+C")]
    [InlineData("Shift+Win+Ctrl+F5", true, "Ctrl+Shift+Win+F5")]
    [InlineData("  ", true, "")]
    [InlineData("F12", true, "F12")]
    [InlineData("Ctrl+Alt", false, "")]
    [InlineData("Ctrl+A+B", false, "")]
    [InlineData("Ctrl+-", false, "")]
    [InlineData(null, false, "")]
    public void HotkeyFormat_Normalize(string? input, bool ok, string expected)
    {
        Assert.Equal(ok, HotkeyFormat.TryNormalize(input, out var norm));
        Assert.Equal(expected, norm);
    }

    [Fact]
    public void Hotkeys_DefaultsAndLabels()
    {
        Assert.Equal(6, HotkeyActions.All.Count);
        Assert.All(HotkeyActions.All, a => Assert.True(HotkeyActions.Defaults.ContainsKey(a)));
        Assert.Equal("Przełącz kamerę", HotkeyActions.Label(HotkeyActions.SwitchCamera));
        Assert.Equal("Połącz / rozłącz", HotkeyActions.Label(HotkeyActions.StartStop));
        Assert.Equal("Ctrl+Alt+OemMinus", new HotkeySettings().Get(HotkeyActions.ZoomOut));
        Assert.True(HotkeyFormat.TryParse("Ctrl+Alt+OemPlus", out var ctrl, out var alt, out var shift, out var win, out var key));
        Assert.True(ctrl && alt && !shift && !win);
        Assert.Equal("OemPlus", key);
    }
}
