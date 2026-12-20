using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using PhoneCam.Media.Rendering;
using PhoneCam.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace PhoneCam.Media.Tests;

/// <summary>Test prawdziwego okna: VideoView w oknie WPF, swap chain, kliknięcia, zmiana rozmiaru, zamknięcie.</summary>
public class VideoViewTests
{
    private readonly ITestOutputHelper _out;
    public VideoViewTests(ITestOutputHelper output) => _out = output;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [Fact]
    public void View_shows_video_maps_clicks_and_survives_resize()
    {
        var log = new List<string>();
        using var enc = SyntheticEncoder.TryCreate(VideoCodec.H264, 640, 360, false, log);
        if (enc == null) return;
        var clock = new FakeClock();
        using var pipeline = new VideoPipeline(clock);
        Exception? error = null;
        var results = new List<string>();
        (double X, double Y)? click = null;
        bool doubleClick = false, hasVideo = false;
        double displayedFps = 0;

        var thread = new Thread(() =>
        {
            try
            {
                var view = new VideoView { Pipeline = pipeline };
                var window = new Window { Width = 800, Height = 600, Content = view, Title = "PhoneCam test", ShowActivated = false };
                view.PreviewClicked += (x, y) => click = (x, y);
                view.PreviewDoubleClicked += () => doubleClick = true;
                view.HasVideoChanged += v => { if (v) hasVideo = true; };
                window.Show();

                var feeder = new Thread(() =>
                {
                    pipeline.OnVideoConfig(new VideoStreamConfig(1, VideoCodec.H264, 640, 360, 30, 4_000_000, false, "sdr",
                        "bt709", "limited", 90, true, enc.CodecConfig));
                    for (int i = 0; i < 90; i++)
                    {
                        foreach (var au in enc.EncodeNext(i == 0))
                        {
                            long now = PcClock.NowUs;
                            clock.Offset = now - au.PtsUs;
                            pipeline.OnVideoPacket(new VideoPacket(au.PtsUs, au.IsKey, au.Data, now, 1));
                        }
                        Thread.Sleep(i == 0 ? 300 : 33);
                    }
                }) { IsBackground = true };
                feeder.Start();

                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                int step = 0;
                timer.Tick += (_, _) =>
                {
                    step++;
                    displayedFps = Math.Max(displayedFps, pipeline.LastStats?.DisplayedFps ?? 0);
                    if (step == 1)
                    {
                        // Klik w środek okna potomnego (obraz pionowy 360x640 po obrocie, wyśrodkowany).
                        var hwnd = view.Handle;
                        var size = view.RenderSize;
                        var src = PresentationSource.FromVisual(view);
                        double scale = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                        int cx = (int)(size.Width * scale / 2), cy = (int)(size.Height * scale / 2);
                        SendMessage(hwnd, NativeMethods.WM_LBUTTONDOWN, IntPtr.Zero, (IntPtr)((cy << 16) | cx));
                        SendMessage(hwnd, NativeMethods.WM_LBUTTONDOWN, IntPtr.Zero, (IntPtr)((cy << 16) | 2)); // pas letterboxu
                        SendMessage(hwnd, NativeMethods.WM_LBUTTONDBLCLK, IntPtr.Zero, (IntPtr)((cy << 16) | cx));
                        window.Width = 1100; window.Height = 500; // zmiana rozmiaru w trakcie
                    }
                    else if (step == 2)
                    {
                        window.WindowState = WindowState.Minimized;
                    }
                    else if (step == 3)
                    {
                        window.WindowState = WindowState.Normal;
                        results.Add(pipeline.LastStats?.ToString() ?? "brak statystyk");
                    }
                    else
                    {
                        timer.Stop();
                        window.Close();
                        frame.Continue = false;
                    }
                };
                timer.Start();
                Dispatcher.PushFrame(frame);
                feeder.Join();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(30_000), "Test okna nie zakończył się w 30 s");
        foreach (var r in results) _out.WriteLine(r);
        Assert.Null(error);
        Assert.True(hasVideo, "HasVideo nie zmieniło się na true");
        Assert.NotNull(click);
        _out.WriteLine($"Klik: {click}");
        // Środek ekranu = środek obrazu niezależnie od obrotu i lustra; drugi klik (pas) zignorowany.
        Assert.Equal(0.5, click!.Value.X, 1);
        Assert.Equal(0.5, click.Value.Y, 1);
        Assert.True(doubleClick);
        Assert.True(displayedFps > 5, $"Wyświetlono tylko {displayedFps:0.0} kl/s");
    }
}
