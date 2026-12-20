using System.Runtime.InteropServices;
using PhoneCam.Outputs.VirtualCamera;

namespace PhoneCam.VCam.Tests;

/// <summary>
/// Testy natywnego źródła mediów bez rejestracji w systemie: DLL ładowana przez LoadLibrary,
/// obiekt tworzony przez DllGetClassObject w osobnym procesie, klatki przez pamięć współdzieloną
/// zapisywane przez <see cref="SharedFrameWriter"/> (ten sam kod co w aplikacji).
/// </summary>
public sealed class MediaSourceTests
{
    [Fact]
    public void Dll_exports_all_entry_points()
    {
        nint handle = NativeLibrary.Load(NativeArtifacts.DllPath);
        try
        {
            string[] exports =
            {
                "DllGetClassObject", "DllCanUnloadNow", "DllRegisterServer", "DllUnregisterServer",
                "PhoneCamVCam_Start", "PhoneCamVCam_Stop", "PhoneCamVCam_IsStarted", "PhoneCamVCam_IsRegistered",
                "PhoneCamVCam_IsSupported", "PhoneCamVCam_LastError", "PhoneCamVCam_GetLastErrorText",
                "PhoneCamVCam_SetSharedNamespace",
            };
            foreach (var name in exports)
                Assert.True(NativeLibrary.TryGetExport(handle, name, out _), $"Brak eksportu {name}");
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    [Fact]
    public unsafe void Native_api_reports_support_and_does_not_start_without_registration()
    {
        nint handle = NativeLibrary.Load(NativeArtifacts.DllPath);
        try
        {
            var isSupported = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_IsSupported");
            var isStarted = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_IsStarted");
            var stop = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_Stop");
            Assert.Equal(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? 1 : 0, isSupported());
            Assert.Equal(0, isStarted());
            Assert.Equal(VirtualCameraNative.SFalse, stop()); // nic nie było uruchomione
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    [Fact]
    public void Source_1080p_shows_no_signal_then_exact_frames_from_writer()
    {
        using var host = new MediaSourceHost(mediaTypeIndex: 0);
        Assert.Contains("NOSIGNAL OK 1920 1080", host.NoSignalLine);

        using var writer = new SharedFrameWriter(host.SharedNamespace);
        Assert.True(writer.TryConnect(), $"TryConnect: błąd {writer.LastConnectError}");
        Assert.True(writer.ConsumerActive, "Źródło po Start powinno zgłaszać aktywnego konsumenta");
        Assert.Equal((1920, 1080), writer.RequestedSize);

        // 1) Klatka w rozmiarze docelowym (ze stride z zapasem) – musi dojść bit w bit.
        var frame = FramePatterns.Checker(1920, 1080, stridePadding: 64, seed: 3);
        Assert.True(writer.WriteFrame(frame));
        byte[] pulled = host.PullFrame(out int w, out int h);
        Assert.Equal((1920, 1080), (w, h));
        Assert.Equal(FramePatterns.Tight(frame), pulled);

        // 2) Węższa klatka 4:3 – pasy po bokach czarne, środek bez zmian (skala 1:1 w pionie).
        var narrow = FramePatterns.Checker(1440, 1080, seed: 9);
        Assert.True(writer.WriteFrame(narrow));
        pulled = host.PullFrame(out _, out _);
        byte[] narrowTight = FramePatterns.Tight(narrow);
        for (int y = 0; y < 1080; y += 37)
        {
            Assert.Equal(16, pulled[y * 1920 + 0]);
            Assert.Equal(16, pulled[y * 1920 + 239]);
            Assert.Equal(16, pulled[y * 1920 + 1680]);
            Assert.Equal(16, pulled[y * 1920 + 1919]);
            Assert.Equal(narrowTight.AsSpan(y * 1440, 1440).ToArray(), pulled.AsSpan(y * 1920 + 240, 1440).ToArray());
        }
        int uv = 1920 * 1080;
        Assert.Equal(128, pulled[uv + 0]);
        Assert.Equal(128, pulled[uv + 1919]);
        Assert.Equal(narrowTight.AsSpan(1440 * 1080, 1440).ToArray(), pulled.AsSpan(uv + 240, 1440).ToArray());

        // 3) Producent milczy > 500 ms – źródło wraca do ekranu "brak sygnału" (ciemne tło Y=20).
        Thread.Sleep(SharedFrameLayout.StaleFrameTimeoutMs + 300);
        pulled = host.PullFrame(out _, out _);
        Assert.Equal(20, pulled[0]);
        double average = pulled.AsSpan(0, 1920 * 1080).ToArray().Average(b => (double)b);
        Assert.True(average < 40, $"Średnia jasność ekranu brak sygnału: {average}");

        // 4) Nowa klatka – znowu obraz z aplikacji.
        var again = FramePatterns.Checker(1920, 1080, seed: 21);
        Assert.True(writer.WriteFrame(again));
        Assert.Equal(FramePatterns.Tight(again), host.PullFrame(out _, out _));
        Assert.True(writer.LastFrameNumber >= 3);

        host.Quit();
        Assert.False(writer.ConsumerActive, "Po Stop/Shutdown źródło nie może zgłaszać konsumenta");
    }

    [Fact]
    public void Source_720p_requests_smaller_size_and_receives_scaled_frames()
    {
        using var host = new MediaSourceHost(mediaTypeIndex: 1);
        Assert.Contains("NOSIGNAL OK 1280 720", host.NoSignalLine);

        using var writer = new SharedFrameWriter(host.SharedNamespace);
        Assert.True(writer.TryConnect());
        Assert.Equal((1280, 720), writer.RequestedSize);

        var source = FramePatterns.Gradient(1920, 1080);
        Assert.True(writer.WriteFrame(source));
        byte[] pulled = host.PullFrame(out int w, out int h);
        Assert.Equal((1280, 720), (w, h));

        // Dokładnie to, co liczy skaler (transport bez strat)...
        var expected = new byte[1280 * 720 * 3 / 2];
        unsafe
        {
            fixed (byte* p = expected) new Nv12Scaler().Scale(source, p, 1280, 720);
        }
        Assert.Equal(expected, pulled);

        // ...i sensowny wynik skalowania: gradient zachowany, chroma stała.
        for (int x = 0; x < 1280; x += 97)
        {
            int ideal = 16 + (int)Math.Round((x + 0.5) * 1.5 - 0.5) * 219 / 1919;
            Assert.InRange(pulled[360 * 1280 + x], ideal - 2, ideal + 2);
        }
        Assert.Equal(100, pulled[1280 * 720 + 640]);
        Assert.Equal(160, pulled[1280 * 720 + 641]);

        host.Quit();
    }
}
