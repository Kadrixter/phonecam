using System.Windows.Threading;
using PhoneCam.App.Services;
using PhoneCam.App.ViewModels.Outputs;

namespace PhoneCam.App.ViewModels;

/// <summary>Strona "Wyjścia": wirtualna kamera, NDI, RTSP, SRT – mogą działać jednocześnie.</summary>
public sealed class OutputsViewModel : IDisposable
{
    private readonly AppServices _app;
    private readonly DispatcherTimer _timer;

    public OutputsViewModel(AppServices app)
    {
        _app = app;
        VirtualCamera = new VirtualCameraViewModel(app);
        Ndi = new NdiViewModel(app);
        Rtsp = new RtspViewModel(app);
        Srt = new SrtViewModel(app);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            Ndi.Tick();
            Rtsp.Tick();
            Srt.Tick();
            VirtualCamera.Refresh();
        };
        _timer.Start();
    }

    public VirtualCameraViewModel VirtualCamera { get; }
    public NdiViewModel Ndi { get; }
    public RtspViewModel Rtsp { get; }
    public SrtViewModel Srt { get; }

    /// <summary>Włącza wyjścia, które były włączone przy poprzednim zamknięciu.</summary>
    public async Task RestoreAsync()
    {
        var o = _app.Config.Outputs;
        if (o.VirtualCamera.Enabled && VirtualCamera.IsRegistered) await VirtualCamera.SetEnabledAsync(true);
        if (o.Ndi.Enabled) await Ndi.SetEnabledAsync(true);
        if (o.Rtsp.Enabled) await Rtsp.SetEnabledAsync(true);
        if (o.Srt.Enabled) await Srt.SetEnabledAsync(true);
    }

    public void Dispose()
    {
        _timer.Stop();
        VirtualCamera.Dispose();
        Ndi.Dispose();
        Rtsp.Dispose();
        Srt.Dispose();
    }
}
