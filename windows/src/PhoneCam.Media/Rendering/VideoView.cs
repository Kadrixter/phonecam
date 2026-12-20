using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using PhoneCam.Core;
using static PhoneCam.Media.Rendering.NativeMethods;

namespace PhoneCam.Media.Rendering;

/// <summary>
/// Podgląd wideo: okno potomne z swap chainem DXGI, klatki z dekodera rysowane bez kopiowania przez CPU.
/// Uwaga na "airspace": elementy WPF nie narysują się nad tą kontrolką – gdy <see cref="HasVideo"/> = false,
/// UI powinno pokazać własny komunikat obok albo zamiast kontrolki.
/// Użycie: <c>&lt;media:VideoView Pipeline="{Binding Pipeline}" /&gt;</c> albo <c>view.Pipeline = pipeline;</c>.
/// </summary>
public sealed class VideoView : HwndHost
{
    private const string LogTag = "Podgląd";
    private const string ClassName = "PhoneCamVideoView";
    private static readonly object ClassGate = new();
    private static bool _classRegistered;
    private static IntPtr _backgroundBrush;

    private IntPtr _hwnd;
    private VideoRenderer? _renderer;

    public static readonly DependencyProperty PipelineProperty = DependencyProperty.Register(
        nameof(Pipeline), typeof(VideoPipeline), typeof(VideoView),
        new PropertyMetadata(null, (d, e) => ((VideoView)d).OnPipelineChanged((VideoPipeline?)e.OldValue, (VideoPipeline?)e.NewValue)));

    private static readonly DependencyPropertyKey HasVideoPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasVideo), typeof(bool), typeof(VideoView), new PropertyMetadata(false));

    public static readonly DependencyProperty HasVideoProperty = HasVideoPropertyKey.DependencyProperty;

    /// <summary>Źródło klatek. Można zmieniać w dowolnej chwili (także na null).</summary>
    public VideoPipeline? Pipeline
    {
        get => (VideoPipeline?)GetValue(PipelineProperty);
        set => SetValue(PipelineProperty, value);
    }

    /// <summary>Czy na podglądzie jest obraz (false: brak sygnału / po rozłączeniu).</summary>
    public bool HasVideo => (bool)GetValue(HasVideoProperty);

    /// <summary>Zmiana <see cref="HasVideo"/> (wątek UI).</summary>
    public event Action<bool>? HasVideoChanged;

    /// <summary>
    /// Kliknięcie w obraz: współrzędne 0..1 w obrazie wysłanym przez telefon (po uwzględnieniu letterboxu
    /// i transformacji rotation/mirror) – gotowe do tap-to-focus. Kliknięcia poza obrazem są ignorowane. Wątek UI.
    /// </summary>
    public event Action<double, double>? PreviewClicked;

    /// <summary>Dwuklik w podgląd (np. pełny ekran). Wątek UI.</summary>
    public event Action? PreviewDoubleClicked;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClass();
        _hwnd = CreateWindowEx(0, ClassName, "", WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0, 1, 1, hwndParent.Handle, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowEx nie powiódł się: {Marshal.GetLastWin32Error()}");
        GetClientRect(_hwnd, out var rc);
        _renderer = new VideoRenderer(_hwnd, rc.Right - rc.Left, rc.Bottom - rc.Top) { Pipeline = Pipeline };
        _renderer.HasVideoChanged += OnRendererHasVideoChanged;
        Pipeline?.AttachTarget(_renderer);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        var r = _renderer;
        _renderer = null;
        if (r != null)
        {
            Pipeline?.DetachTarget(r);
            r.HasVideoChanged -= OnRendererHasVideoChanged;
            r.Dispose();
        }
        DestroyWindow(hwnd.Handle);
        _hwnd = IntPtr.Zero;
        SetHasVideo(false);
    }

    private void OnPipelineChanged(VideoPipeline? oldValue, VideoPipeline? newValue)
    {
        var r = _renderer;
        if (r == null) return;
        oldValue?.DetachTarget(r);
        r.OnStreamReset();
        r.Pipeline = newValue;
        newValue?.AttachTarget(r);
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                handled = true;
                return (IntPtr)1;

            case WM_PAINT:
                {
                    BeginPaint(hwnd, out var ps);
                    if (_renderer is not { HasSwapChain: true })
                    {
                        GetClientRect(hwnd, out var rc);
                        FillRect(ps.hdc, ref rc, _backgroundBrush);
                    }
                    EndPaint(hwnd, ref ps);
                    _renderer?.Invalidate();
                    handled = true;
                    return IntPtr.Zero;
                }

            case WM_SIZE:
                if ((long)wParam != SIZE_MINIMIZED)
                    _renderer?.Resize(LoWord(lParam) & 0xFFFF, HiWord(lParam) & 0xFFFF);
                else
                    _renderer?.Resize(0, 0);
                break;

            case WM_DISPLAYCHANGE:
                _renderer?.Invalidate();
                break;

            case WM_LBUTTONDOWN:
                OnClick(LoWord(lParam), HiWord(lParam));
                break;

            case WM_LBUTTONDBLCLK:
                try { PreviewDoubleClicked?.Invoke(); }
                catch (Exception ex) { Log.Warn(LogTag, "Obsługa PreviewDoubleClicked zgłosiła wyjątek", ex); }
                handled = true;
                return IntPtr.Zero;
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private void OnClick(int x, int y)
    {
        var g = _renderer?.Geometry;
        if (g == null || PreviewClicked == null) return;
        GetClientRect(_hwnd, out var rc);
        // Środek piksela, żeby skrajne kliknięcia dawały wartości wewnątrz 0..1.
        if (!ViewGeometry.TryMapViewToSource(x + 0.5, y + 0.5, rc.Right - rc.Left, rc.Bottom - rc.Top,
                g.Width, g.Height, g.Rotation, g.Mirror, out var sx, out var sy))
            return;
        try { PreviewClicked?.Invoke(Math.Clamp(sx, 0, 1), Math.Clamp(sy, 0, 1)); }
        catch (Exception ex) { Log.Warn(LogTag, "Obsługa PreviewClicked zgłosiła wyjątek", ex); }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // Rozmiar w pikselach fizycznych przyjdzie w WM_SIZE; tu tylko odświeżenie.
        _renderer?.Invalidate();
    }

    private void OnRendererHasVideoChanged(bool value)
    {
        // Z wątku renderera na wątek UI.
        Dispatcher.BeginInvoke(() => SetHasVideo(value));
    }

    private void SetHasVideo(bool value)
    {
        if (HasVideo == value) return;
        SetValue(HasVideoPropertyKey, value);
        try { HasVideoChanged?.Invoke(value); }
        catch (Exception ex) { Log.Warn(LogTag, "Obsługa HasVideoChanged zgłosiła wyjątek", ex); }
    }

    private static void EnsureClass()
    {
        lock (ClassGate)
        {
            if (_classRegistered) return;
            // Kolor tła = VideoBlitter.Background (#111113), COLORREF to 0x00BBGGRR.
            _backgroundBrush = CreateSolidBrush(0x00131111);
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                style = CS_DBLCLKS,
                lpfnWndProc = GetProcAddress(GetModuleHandle("user32.dll"), "DefWindowProcW"),
                hInstance = GetModuleHandle(null),
                hCursor = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW),
                hbrBackground = IntPtr.Zero,
                lpszClassName = ClassName,
            };
            if (RegisterClassEx(ref wc) == 0)
            {
                int err = Marshal.GetLastWin32Error();
                const int ERROR_CLASS_ALREADY_EXISTS = 1410;
                if (err != ERROR_CLASS_ALREADY_EXISTS)
                    throw new InvalidOperationException($"RegisterClassEx nie powiódł się: {err}");
            }
            _classRegistered = true;
        }
    }
}
