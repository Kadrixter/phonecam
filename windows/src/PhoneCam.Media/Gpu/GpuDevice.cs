using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using PhoneCam.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ID3D11Device = Vortice.Direct3D11.ID3D11Device;
using ID3D11DeviceContext = Vortice.Direct3D11.ID3D11DeviceContext;
using ID3D11VideoDevice = Vortice.Direct3D11.ID3D11VideoDevice;

namespace PhoneCam.Media.Gpu;

/// <summary>
/// Wspólne urządzenie D3D11 dekodera (D3D11VA) i renderera (video processor + swap chain).
/// Dzięki temu klatka z dekodera trafia na ekran bez kopiowania przez CPU.
/// Licznik referencji: pipeline i każdy renderer trzymają własną referencję (AddRef/Release).
/// </summary>
internal sealed unsafe class GpuDevice
{
    private const string Tag = "GPU";
    private static int _nextId;

    private int _refs = 1;
    private AVBufferRef* _hwDeviceRef;

    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public ID3D11VideoDevice VideoDevice { get; }
    public ID3D11VideoContext1 VideoContext { get; }
    public string AdapterName { get; }
    public bool IsWarp { get; }

    /// <summary>
    /// Blokada kontekstu urządzenia. Tę samą blokadę dostaje FFmpeg (AVD3D11VADeviceContext.lock),
    /// więc dekodowanie, kopiowanie do CPU i VideoProcessorBlt nigdy się nie przeplatają.
    /// </summary>
    public object Lock { get; } = new();

    private GpuDevice(ID3D11Device device, ID3D11DeviceContext context, string adapterName, bool warp)
    {
        Device = device;
        Context = context;
        AdapterName = adapterName;
        IsWarp = warp;
        VideoDevice = device.QueryInterface<ID3D11VideoDevice>();
        VideoContext = context.QueryInterface<ID3D11VideoContext1>();
        using (var mt = context.QueryInterface<ID3D11Multithread>())
            mt.SetMultithreadProtected(true);
    }

    /// <summary>Tworzy urządzenie sprzętowe (z obsługą wideo), a gdy się nie da – WARP (bez dekodowania sprzętowego).</summary>
    public static GpuDevice? TryCreate(out string? error)
    {
        error = null;
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
        var flags = DeviceCreationFlags.VideoSupport | DeviceCreationFlags.BgraSupport;
        foreach (var (driver, warp) in new[] { (DriverType.Hardware, false), (DriverType.Warp, true) })
        {
            try
            {
                var hr = D3D11.D3D11CreateDevice(null, driver, flags, levels, out ID3D11Device? device, out _, out ID3D11DeviceContext? context);
                if (hr.Failure || device == null || context == null)
                {
                    error = $"D3D11CreateDevice ({driver}) nie powiódł się: 0x{hr.Code:X8}";
                    Log.Warn(Tag, error);
                    continue;
                }
                string name = "?";
                try
                {
                    using var dxgi = device.QueryInterface<IDXGIDevice>();
                    using var adapter = dxgi.GetAdapter();
                    name = adapter.Description.Description;
                }
                catch (Exception ex) { Log.Warn(Tag, "Nie udało się odczytać nazwy karty graficznej", ex); }

                var gpu = new GpuDevice(device, context, name, warp);
                Log.Info(Tag, $"Utworzono urządzenie D3D11 #{gpu.Id}: {name}{(warp ? " (WARP, programowe)" : "")}, poziom {device.FeatureLevel}");
                return gpu;
            }
            catch (Exception ex)
            {
                error = $"Nie udało się utworzyć urządzenia D3D11 ({driver}): {ex.Message}";
                Log.Warn(Tag, error, ex);
            }
        }
        return null;
    }

    /// <summary>Urządzenie zostało usunięte (reset sterownika, odłączenie karty, TDR).</summary>
    public bool IsRemoved
    {
        get
        {
            try { return Device.DeviceRemovedReason.Failure; }
            catch { return true; }
        }
    }

    public GpuDevice AddRef()
    {
        if (Interlocked.Increment(ref _refs) <= 1)
            throw new ObjectDisposedException(nameof(GpuDevice));
        return this;
    }

    public void Release()
    {
        var left = Interlocked.Decrement(ref _refs);
        if (left != 0) return;
        lock (Lock)
        {
            if (_hwDeviceRef != null)
            {
                var r = _hwDeviceRef;
                ffmpeg.av_buffer_unref(&r);
                _hwDeviceRef = null;
            }
        }
        VideoContext.Dispose();
        VideoDevice.Dispose();
        Context.Dispose();
        Device.Dispose();
        Log.Info(Tag, $"Zwolniono urządzenie D3D11 #{Id}");
    }

    /// <summary>
    /// Zwraca nową referencję na AVHWDeviceContext (D3D11VA) opakowujący to urządzenie.
    /// Wołający zwalnia ją av_buffer_unref (zwykle robi to avcodec_free_context).
    /// </summary>
    public AVBufferRef* CreateHwDeviceRef()
    {
        if (IsWarp) return null;
        lock (Lock)
        {
            if (_hwDeviceRef == null)
            {
                var buf = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
                if (buf == null) return null;
                var devCtx = (AVHWDeviceContext*)buf->data;
                var d3d = (AVD3D11VADeviceContext*)devCtx->hwctx;

                // FFmpeg zwalnia device/context przy niszczeniu kontekstu, więc oddajemy mu własne referencje.
                Marshal.AddRef(Device.NativePointer);
                d3d->device = (FFmpeg.AutoGen.ID3D11Device*)Device.NativePointer;

                var handle = GCHandle.Alloc(Lock);
                d3d->lock_ctx = (void*)GCHandle.ToIntPtr(handle);
                d3d->@lock = new AVD3D11VADeviceContext_lock_func { Pointer = (IntPtr)(delegate* unmanaged[Cdecl]<void*, void>)&LockCallback };
                d3d->unlock = new AVD3D11VADeviceContext_unlock_func { Pointer = (IntPtr)(delegate* unmanaged[Cdecl]<void*, void>)&UnlockCallback };
                devCtx->user_opaque = (void*)GCHandle.ToIntPtr(handle);
                devCtx->free = new AVHWDeviceContext_free_func { Pointer = (IntPtr)(delegate* unmanaged[Cdecl]<AVHWDeviceContext*, void>)&FreeCallback };

                int ret = ffmpeg.av_hwdevice_ctx_init(buf);
                if (ret < 0)
                {
                    Log.Warn(Tag, $"av_hwdevice_ctx_init(D3D11VA) nie powiódł się: {FFmpegUtil.ErrorText(ret)}");
                    ffmpeg.av_buffer_unref(&buf);
                    return null;
                }
                _hwDeviceRef = buf;
            }
            return ffmpeg.av_buffer_ref(_hwDeviceRef);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void LockCallback(void* ctx) => Monitor.Enter(GCHandle.FromIntPtr((IntPtr)ctx).Target!);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void UnlockCallback(void* ctx) => Monitor.Exit(GCHandle.FromIntPtr((IntPtr)ctx).Target!);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void FreeCallback(AVHWDeviceContext* ctx)
    {
        // Wołane przez FFmpeg, gdy ostatnia referencja na kontekst znika (po zwolnieniu wszystkich klatek).
        if (ctx->user_opaque != null)
        {
            GCHandle.FromIntPtr((IntPtr)ctx->user_opaque).Free();
            ctx->user_opaque = null;
        }
    }
}
