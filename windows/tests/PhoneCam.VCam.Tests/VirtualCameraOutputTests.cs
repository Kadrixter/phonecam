using PhoneCam.Outputs.VirtualCamera;

namespace PhoneCam.VCam.Tests;

/// <summary>
/// Testy klasy dla UI bez tworzenia prawdziwej kamery (komponent nie jest rejestrowany w testach).
/// </summary>
public sealed class VirtualCameraOutputTests
{
    [Fact]
    public void Reports_windows_11_support()
    {
        Assert.Equal(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000), VirtualCameraOutput.IsSupported);
    }

    [Fact]
    public void Clsid_matches_native_component()
    {
        Assert.Equal(new Guid("1D68BF58-6291-48BC-8743-D19E24B54C60"), VirtualCameraOutput.SourceClsid);
    }

    [Fact]
    public void Without_registration_start_fails_with_polish_hint_and_no_camera_is_created()
    {
        if (VirtualCameraOutput.IsRegistered)
        {
            // Na maszynie z zainstalowanym PhoneCam ten scenariusz nie występuje.
            return;
        }
        using var output = new VirtualCameraOutput(@"Local\PcVCamTest_" + Guid.NewGuid().ToString("N") + "_");
        int events = 0;
        output.StatusChanged += (_, _) => Interlocked.Increment(ref events);

        Assert.Equal(VirtualCameraState.NotRegistered, output.State);
        Assert.False(output.Start("PhoneCam"));
        Assert.Equal(VirtualCameraState.NotRegistered, output.State);
        Assert.StartsWith("Nie zarejestrowano komponentu", output.Status);
        Assert.Contains("Zarejestruj", output.Status);
        Assert.False(output.IsRunning);
        Assert.False(output.ConsumerActive);

        // Klatki przy nieaktywnej kamerze są ignorowane bez wyjątków.
        output.OnDecodedFrame(FramePatterns.Checker(64, 36));
        Assert.Equal(0, output.FramesWritten);
    }

    [Fact]
    public void Active_status_text_is_polish()
    {
        Assert.Equal("Wirtualna kamera aktywna – PhoneCam", VirtualCameraOutput.ActiveText("PhoneCam", false, (1920, 1080)));
        Assert.Equal("Wirtualna kamera aktywna – PhoneCam (w użyciu, 1280×720)",
            VirtualCameraOutput.ActiveText("PhoneCam", true, (1280, 720)));
    }

    [Fact]
    public void Writer_without_consumer_cannot_create_global_section_but_never_throws()
    {
        // Zwykły użytkownik nie ma SeCreateGlobalPrivilege – wtedy TryConnect zwraca false i aplikacja
        // ponawia próbę, aż sekcję utworzy źródło w Frame Serverze. Z uprawnieniami admina może się udać.
        using var writer = new SharedFrameWriter();
        bool connected = writer.TryConnect();
        if (!connected)
        {
            Assert.NotEqual(0, writer.LastConnectError);
            Assert.False(writer.IsConnected);
            Assert.False(writer.WriteFrame(FramePatterns.Checker(64, 36)));
        }
    }
}
