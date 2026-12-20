using PhoneCam.Core;
using PhoneCam.Media.Decoding;
using PhoneCam.Media.Gpu;
using Vortice.DXGI;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace PhoneCam.Media.Rendering;

/// <summary>Geometria ostatnio pokazanej klatki (do mapowania kliknięć).</summary>
internal sealed record FrameGeometry(int Width, int Height, int Rotation, bool Mirror);

/// <summary>
/// Renderer okna: własny wątek, swap chain DXGI (flip discard, 2 bufory) na tym samym urządzeniu
/// co dekoder. Pokazuje zawsze najnowszą klatkę (pośrednie pomija), Present bez czekania na VSync.
/// Obsługuje zmianę rozmiaru, minimalizację i utratę urządzenia.
/// </summary>
internal sealed class VideoRenderer : IVideoFrameTarget, IDisposable
{
    private const string Tag = "Render";

    private readonly IntPtr _hwnd;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _stop;

    private VideoFrame? _pending;
    private int _resetRequested, _resizeRequested, _redrawRequested;
    private volatile int _width, _height;

    // Stan wątku renderera.
    private VideoFrame? _current;
    private GpuDevice? _gpu;
    private IDXGISwapChain1? _swapChain;
    private VideoBlitter? _blitter;
    private int _bufW, _bufH;
    private bool _hasVideo;
    private bool _occluded;
    private const int OccludedCode = 0x087A0001; // DXGI_STATUS_OCCLUDED
    private string? _lastError;

    public VideoRenderer(IntPtr hwnd, int width, int height)
    {
        _hwnd = hwnd;
        _width = width;
        _height = height;
        _thread = new Thread(Run) { IsBackground = true, Name = "PhoneCam.Render", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Pipeline, któremu raportujemy wyświetlenia i utratę urządzenia.</summary>
    public VideoPipeline? Pipeline { get; set; }

    /// <summary>Zmiana stanu "jest obraz" (wołane z wątku renderera).</summary>
    public event Action<bool>? HasVideoChanged;

    /// <summary>Geometria ostatniej pokazanej klatki albo null (brak obrazu).</summary>
    public FrameGeometry? Geometry { get; private set; }

    /// <summary>Czy swap chain już istnieje (inaczej okno maluje tło przez GDI).</summary>
    public bool HasSwapChain => Volatile.Read(ref _swapChain) != null;

    public void OnFrame(VideoFrame frame)
    {
        if (_stop) return;
        Interlocked.Exchange(ref _pending, frame.AddRef())?.Release();
        _wake.Set();
    }

    public void OnStreamReset()
    {
        Interlocked.Exchange(ref _pending, null)?.Release();
        Volatile.Write(ref _resetRequested, 1);
        _wake.Set();
    }

    /// <summary>Nowy rozmiar obszaru klienta (piksele fizyczne). Wołane z wątku UI.</summary>
    public void Resize(int width, int height)
    {
        _width = Math.Max(0, width);
        _height = Math.Max(0, height);
        Volatile.Write(ref _resizeRequested, 1);
        _wake.Set();
    }

    /// <summary>Przerysowanie bieżącej klatki (WM_PAINT, zmiana DPI).</summary>
    public void Invalidate()
    {
        Volatile.Write(ref _redrawRequested, 1);
        _wake.Set();
    }

    private void Run()
    {
        while (!_stop)
        {
            _wake.WaitOne(250);
            if (_stop) break;
            try
            {
                bool reset = Interlocked.Exchange(ref _resetRequested, 0) == 1;
                if (reset)
                {
                    _current?.Release();
                    _current = null;
                    Geometry = null;
                    SetHasVideo(false);
                }
                var frame = Interlocked.Exchange(ref _pending, null);
                if (frame != null)
                {
                    _current?.Release();
                    _current = frame;
                }
                bool resize = Interlocked.Exchange(ref _resizeRequested, 0) == 1;
                bool redraw = Interlocked.Exchange(ref _redrawRequested, 0) == 1;
                if (frame == null && !resize && !redraw && !reset) continue;
                Render(frame != null);
            }
            catch (Exception ex)
            {
                if (ex.Message != _lastError)
                {
                    _lastError = ex.Message;
                    Log.Error(Tag, "Błąd renderowania – odtwarzam swap chain", ex);
                }
                ReleaseSwapChain();
                Thread.Sleep(100);
            }
        }
        _current?.Release();
        _current = null;
        Interlocked.Exchange(ref _pending, null)?.Release();
        ReleaseSwapChain();
        _gpu?.Release();
        _gpu = null;
    }

    private void Render(bool newFrame)
    {
        var frame = _current;
        var gpu = frame?.Gpu ?? _gpu;
        if (gpu == null) return; // brak urządzenia i klatek – okno maluje tło przez GDI
        if (!ReferenceEquals(gpu, _gpu))
        {
            ReleaseSwapChain();
            _gpu?.Release();
            _gpu = gpu.AddRef();
        }
        int w = _width, h = _height;
        if (w <= 0 || h <= 0) return; // zminimalizowane

        EnsureSwapChain(w, h);
        var swap = _swapChain!;
        if (_occluded)
        {
            // Okno niewidoczne (zminimalizowane rodzica, zasłonięte) – nie rysujemy, tylko sprawdzamy stan.
            if (swap.Present(0, PresentFlags.Test).Code == OccludedCode) return;
            _occluded = false;
        }
        bool drawn;
        using (var back = swap.GetBuffer<ID3D11Texture2D>(0))
        {
            lock (gpu.Lock)
            {
                drawn = frame != null && _blitter!.Blit(frame, back, w, h);
                if (!drawn) _blitter!.Clear(back);
            }
        }
        var hr = swap.Present(0, PresentFlags.None);
        if (hr.Code == Vortice.DXGI.ResultCode.DeviceRemoved.Code || hr.Code == Vortice.DXGI.ResultCode.DeviceReset.Code || gpu.IsRemoved)
        {
            HandleDeviceLost(gpu, hr.Code);
            return;
        }
        if (hr.Failure && hr.Code != Vortice.DXGI.ResultCode.WasStillDrawing.Code)
            throw new InvalidOperationException($"Present nie powiódł się: 0x{hr.Code:X8}");
        if (hr.Code == OccludedCode) { _occluded = true; return; }

        if (drawn && frame != null)
        {
            Geometry = new FrameGeometry(frame.Width, frame.Height, frame.Rotation, frame.Mirror);
            if (newFrame) Pipeline?.OnFramePresented(frame);
            SetHasVideo(true);
        }
    }

    private void EnsureSwapChain(int w, int h)
    {
        if (_swapChain != null && _bufW == w && _bufH == h) return;
        var gpu = _gpu!;
        if (_swapChain != null)
        {
            _blitter?.ReleaseOutputViews();
            var r = _swapChain.ResizeBuffers(0, (uint)w, (uint)h, Format.Unknown, SwapChainFlags.None);
            if (r.Failure) throw new InvalidOperationException($"ResizeBuffers nie powiódł się: 0x{r.Code:X8}");
            _bufW = w; _bufH = h;
            return;
        }

        using var dxgiDevice = gpu.Device.QueryInterface<IDXGIDevice1>();
        dxgiDevice.MaximumFrameLatency = 1;
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var desc = new SwapChainDescription1
        {
            Width = (uint)w,
            Height = (uint)h,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput,
            SwapEffect = SwapEffect.FlipDiscard,
            SampleDescription = new SampleDescription(1, 0),
            Scaling = Scaling.Stretch,
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.None,
        };
        var swap = factory.CreateSwapChainForHwnd(gpu.Device, _hwnd, desc);
        factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAll);
        using (var sc3 = swap.QueryInterfaceOrNull<IDXGISwapChain3>())
            sc3?.SetColorSpace1(ColorSpaceType.RgbFullG22NoneP709);
        _blitter = new VideoBlitter(gpu);
        _bufW = w; _bufH = h;
        Volatile.Write(ref _swapChain, swap);
        Log.Info(Tag, $"Swap chain {w}x{h} na \"{gpu.AdapterName}\"");
    }

    private void HandleDeviceLost(GpuDevice gpu, int code)
    {
        string reason;
        try { reason = $"0x{gpu.Device.DeviceRemovedReason.Code:X8}"; } catch { reason = "?"; }
        Log.Warn(Tag, $"Utracono urządzenie GPU (Present 0x{code:X8}, powód {reason}) – czekam na nowe urządzenie z dekodera");
        ReleaseSwapChain();
        if (_current?.Gpu == gpu) { _current.Release(); _current = null; }
        _gpu?.Release();
        _gpu = null;
        Pipeline?.ReportDeviceLost(gpu);
    }

    private void SetHasVideo(bool value)
    {
        if (_hasVideo == value) return;
        _hasVideo = value;
        try { HasVideoChanged?.Invoke(value); }
        catch (Exception ex) { Log.Warn(Tag, "Obsługa HasVideoChanged zgłosiła wyjątek", ex); }
    }

    private void ReleaseSwapChain()
    {
        _blitter?.Dispose();
        _blitter = null;
        var swap = Interlocked.Exchange(ref _swapChain, null);
        swap?.Dispose();
        _bufW = _bufH = 0;
        _occluded = false;
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        if (!_thread.Join(3000)) Log.Warn(Tag, "Wątek renderera nie zakończył się w 3 s");
        else _wake.Dispose();
    }
}
