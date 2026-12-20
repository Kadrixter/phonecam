using System.Runtime.InteropServices;

namespace PhoneCam.Outputs.Ndi;

// Struktury i funkcje NDI SDK 6 (Processing.NDI.structs.h, Processing.NDI.Send.h,
// Processing.NDI.Lib.h). Układ pól zgodny z ABI x64 (MSVC): bool = 1 bajt, enum = int32.

internal static class NdiConstants
{
    public const string LibraryName = "Processing.NDI.Lib.x64.dll";

    /// <summary>NDI_LIB_FOURCC(a,b,c,d) = a | b&lt;&lt;8 | c&lt;&lt;16 | d&lt;&lt;24.</summary>
    public static int FourCC(char a, char b, char c, char d) => a | (b << 8) | (c << 16) | (d << 24);

    /// <summary>NDIlib_FourCC_video_type_NV12: Y, potem przeplecione UV, ten sam stride.</summary>
    public static readonly int FourCCVideoNV12 = FourCC('N', 'V', '1', '2');

    /// <summary>NDIlib_FourCC_audio_type_FLTP: float planarne.</summary>
    public static readonly int FourCCAudioFLTP = FourCC('F', 'L', 'T', 'p');

    /// <summary>NDIlib_frame_format_type_progressive.</summary>
    public const int FrameFormatProgressive = 1;

    /// <summary>NDIlib_send_timecode_synthesize = INT64_MAX.</summary>
    public const long TimecodeSynthesize = long.MaxValue;
}

/// <summary>NDIlib_send_create_t.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NDIlib_send_create_t
{
    public IntPtr p_ndi_name;   // const char* (UTF-8)
    public IntPtr p_groups;     // const char* albo NULL
    [MarshalAs(UnmanagedType.U1)] public bool clock_video;
    [MarshalAs(UnmanagedType.U1)] public bool clock_audio;
}

/// <summary>NDIlib_video_frame_v2_t (72 bajty na x64).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NDIlib_video_frame_v2_t
{
    public int xres;
    public int yres;
    public int FourCC;                 // NDIlib_FourCC_video_type_e
    public int frame_rate_N;
    public int frame_rate_D;
    public float picture_aspect_ratio;
    public int frame_format_type;      // NDIlib_frame_format_type_e
    public long timecode;
    public IntPtr p_data;
    public int line_stride_in_bytes;   // unia z data_size_in_bytes
    public IntPtr p_metadata;
    public long timestamp;
}

/// <summary>NDIlib_audio_frame_v2_t (float planarne, 56 bajtów na x64).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NDIlib_audio_frame_v2_t
{
    public int sample_rate;
    public int no_channels;
    public int no_samples;
    public long timecode;
    public IntPtr p_data;              // float*
    public int channel_stride_in_bytes;
    public IntPtr p_metadata;
    public long timestamp;
}

/// <summary>NDIlib_audio_frame_v3_t (64 bajty na x64).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NDIlib_audio_frame_v3_t
{
    public int sample_rate;
    public int no_channels;
    public int no_samples;
    public long timecode;
    public int FourCC;                 // NDIlib_FourCC_audio_type_e
    public IntPtr p_data;
    public int channel_stride_in_bytes; // unia z data_size_in_bytes
    public IntPtr p_metadata;
    public long timestamp;
}

/// <summary>
/// Dynamicznie ładowany runtime NDI. PhoneCam go nie dołącza (licencja NDI) – użytkownik
/// instaluje NDI Tools / NDI Runtime. Funkcje wołane przez wskaźniki (bez DllImport).
/// </summary>
internal sealed unsafe class NdiRuntime
{
    private readonly IntPtr _lib;

    private NdiRuntime(IntPtr lib, string path)
    {
        _lib = lib;
        LibraryPath = path;
        Initialize = (delegate* unmanaged[Cdecl]<byte>)Get("NDIlib_initialize");
        Destroy = (delegate* unmanaged[Cdecl]<void>)Get("NDIlib_destroy");
        Version = (delegate* unmanaged[Cdecl]<IntPtr>)Get("NDIlib_version");
        IsSupportedCpu = (delegate* unmanaged[Cdecl]<byte>)Get("NDIlib_is_supported_CPU");
        SendCreate = (delegate* unmanaged[Cdecl]<NDIlib_send_create_t*, IntPtr>)Get("NDIlib_send_create");
        SendDestroy = (delegate* unmanaged[Cdecl]<IntPtr, void>)Get("NDIlib_send_destroy");
        SendVideoAsyncV2 = (delegate* unmanaged[Cdecl]<IntPtr, NDIlib_video_frame_v2_t*, void>)Get("NDIlib_send_send_video_async_v2");
        SendAudioV2 = (delegate* unmanaged[Cdecl]<IntPtr, NDIlib_audio_frame_v2_t*, void>)Get("NDIlib_send_send_audio_v2");
        SendGetNoConnections = (delegate* unmanaged[Cdecl]<IntPtr, uint, int>)Get("NDIlib_send_get_no_connections");
    }

    public string LibraryPath { get; }
    public delegate* unmanaged[Cdecl]<byte> Initialize { get; }
    public delegate* unmanaged[Cdecl]<void> Destroy { get; }
    public delegate* unmanaged[Cdecl]<IntPtr> Version { get; }
    public delegate* unmanaged[Cdecl]<byte> IsSupportedCpu { get; }
    public delegate* unmanaged[Cdecl]<NDIlib_send_create_t*, IntPtr> SendCreate { get; }
    public delegate* unmanaged[Cdecl]<IntPtr, void> SendDestroy { get; }
    public delegate* unmanaged[Cdecl]<IntPtr, NDIlib_video_frame_v2_t*, void> SendVideoAsyncV2 { get; }
    public delegate* unmanaged[Cdecl]<IntPtr, NDIlib_audio_frame_v2_t*, void> SendAudioV2 { get; }
    public delegate* unmanaged[Cdecl]<IntPtr, uint, int> SendGetNoConnections { get; }

    private IntPtr Get(string name) => NativeLibrary.GetExport(_lib, name);

    public string VersionString => Marshal.PtrToStringUTF8(Version()) ?? "?";

    private static readonly object Gate = new();
    private static NdiRuntime? _shared;
    private static string? _sharedError;

    /// <summary>Domyślne miejsca szukania runtime'u: zmienne NDI_RUNTIME_DIR_V6/V5, typowe katalogi instalacji, PATH.</summary>
    public static IReadOnlyList<string> DefaultCandidates()
    {
        var list = new List<string>();
        foreach (var env in new[] { "NDI_RUNTIME_DIR_V6", "NDI_RUNTIME_DIR_V5" })
        {
            var dir = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(dir)) list.Add(Path.Combine(dir.Trim().Trim('"'), NdiConstants.LibraryName));
        }
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var rel in new[]
                 {
                     @"NDI\NDI 6 Runtime\v6", @"NDI\NDI 6 Tools\Runtime", @"NDI\NDI 6 SDK\Bin\x64",
                     @"NDI\NDI 5 Runtime\v5", @"NDI\NDI 5 Tools\Runtime", @"NewTek\NDI 5 Runtime\v5",
                 })
            list.Add(Path.Combine(pf, rel, NdiConstants.LibraryName));
        list.Add(Path.Combine(AppContext.BaseDirectory, NdiConstants.LibraryName));
        // Na końcu sama nazwa – standardowe wyszukiwanie DLL (PATH).
        list.Add(NdiConstants.LibraryName);
        return list;
    }

    /// <summary>Wspólny runtime z domyślnych lokalizacji (ładowany raz).</summary>
    public static NdiRuntime? Shared(out string? error)
    {
        lock (Gate)
        {
            if (_shared == null && _sharedError == null) _shared = TryLoad(DefaultCandidates(), out _sharedError);
            error = _sharedError;
            return _shared;
        }
    }

    /// <summary>Próbuje załadować bibliotekę NDI z podanych ścieżek i zainicjalizować ją.</summary>
    public static NdiRuntime? TryLoad(IEnumerable<string> candidates, out string? error)
    {
        foreach (var path in candidates)
        {
            bool isBareName = !path.Contains('\\') && !path.Contains('/');
            if (!isBareName && !File.Exists(path)) continue;
            if (!NativeLibrary.TryLoad(path, out var lib)) continue;
            try
            {
                var rt = new NdiRuntime(lib, path);
                if (rt.IsSupportedCpu() == 0)
                {
                    error = "Procesor nie spełnia wymagań NDI (wymagane SSE4.2).";
                    return null;
                }
                if (rt.Initialize() == 0)
                {
                    error = "Nie udało się zainicjalizować biblioteki NDI.";
                    return null;
                }
                error = null;
                return rt;
            }
            catch (EntryPointNotFoundException ex)
            {
                NativeLibrary.Free(lib);
                error = $"Biblioteka NDI w {path} jest za stara (brak funkcji: {ex.Message}). Zainstaluj NDI 6 Runtime.";
                return null;
            }
        }
        error = NdiOutput.MissingRuntimeMessage;
        return null;
    }
}
