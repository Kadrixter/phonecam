using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PhoneCam.Outputs.VirtualCamera;

/// <summary>
/// Dostęp do PhoneCamVCam.dll. Biblioteka jest ładowana jawnie z katalogu aplikacji
/// (obok PhoneCam.exe, poza paczką single-file), a funkcje wołane przez wskaźniki –
/// dzięki temu nie zależymy od reguł wyszukiwania DLL ani od DllImportResolvera assembly.
/// Raz załadowanej biblioteki nie zwalniamy: kamera musi żyć do końca procesu albo do Stop.
/// </summary>
internal static unsafe class VirtualCameraNative
{
    public const string DllFileName = "PhoneCamVCam.dll";
    public static readonly Guid SourceClsid = new("1D68BF58-6291-48BC-8743-D19E24B54C60");

    private static readonly object LoadLock = new();
    private static Api? _api;

    public const int SOk = 0;
    public const int SFalse = 1;
    public const int RegdbEClassNotReg = unchecked((int)0x80040154);
    public const int EAccessDenied = unchecked((int)0x80070005);
    public const int ErrorNotSupportedHr = unchecked((int)0x80070032);

    /// <summary>Wskaźniki do eksportów DLL.</summary>
    public sealed class Api
    {
        public required string Path { get; init; }
        public required delegate* unmanaged<char*, int> Start { get; init; }
        public required delegate* unmanaged<int> Stop { get; init; }
        public required delegate* unmanaged<int> IsStarted { get; init; }
        public required delegate* unmanaged<int> IsRegistered { get; init; }
        public required delegate* unmanaged<int> IsSupported { get; init; }
        public required delegate* unmanaged<int> LastError { get; init; }
        public required delegate* unmanaged<char*, uint, uint> GetLastErrorText { get; init; }
        public required delegate* unmanaged<char*, void> SetSharedNamespace { get; init; }

        public string LastErrorText()
        {
            uint length = GetLastErrorText(null, 0);
            if (length == 0) return string.Empty;
            var buffer = new char[length + 1];
            fixed (char* p = buffer)
            {
                GetLastErrorText(p, (uint)buffer.Length);
            }
            return new string(buffer, 0, (int)length);
        }
    }

    /// <summary>Katalogi, w których szukamy DLL: katalog exe (single-file), potem katalog bazowy aplikacji.</summary>
    public static IEnumerable<string> CandidateDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? processDir = Environment.ProcessPath is { } exe ? System.IO.Path.GetDirectoryName(exe) : null;
        foreach (var dir in new[] { processDir, AppContext.BaseDirectory })
        {
            if (!string.IsNullOrEmpty(dir) && seen.Add(System.IO.Path.GetFullPath(dir)))
                yield return dir;
        }
    }

    /// <summary>Pełna ścieżka DLL dostarczonej z aplikacją albo null, gdy jej nie ma.</summary>
    public static string? FindDllPath()
    {
        foreach (var dir in CandidateDirectories())
        {
            string path = System.IO.Path.Combine(dir, DllFileName);
            if (File.Exists(path)) return System.IO.Path.GetFullPath(path);
        }
        return null;
    }

    /// <summary>Ścieżka zapisana w HKLM\Software\Classes\CLSID\{...}\InprocServer32 albo null.</summary>
    public static string? GetRegisteredDllPath()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey($@"Software\Classes\CLSID\{SourceClsid:B}\InprocServer32");
            return key?.GetValue(null) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Już załadowane API albo null (bez próby ładowania).</summary>
    public static Api? LoadedApi
    {
        get { lock (LoadLock) return _api; }
    }

    /// <summary>Ładuje DLL (raz). Zwraca null i opis błędu po polsku, gdy się nie da.</summary>
    public static Api? TryLoad(out string? error)
    {
        lock (LoadLock)
        {
            error = null;
            if (_api != null) return _api;

            string? path = FindDllPath();
            if (path == null)
            {
                error = $"Brak pliku {DllFileName} obok aplikacji – zainstaluj PhoneCam ponownie.";
                return null;
            }
            if (!NativeLibrary.TryLoad(path, out nint handle))
            {
                error = $"Nie można załadować {DllFileName} (uszkodzony plik albo brak bibliotek Media Foundation).";
                return null;
            }
            try
            {
                _api = new Api
                {
                    Path = path,
                    Start = (delegate* unmanaged<char*, int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_Start"),
                    Stop = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_Stop"),
                    IsStarted = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_IsStarted"),
                    IsRegistered = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_IsRegistered"),
                    IsSupported = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_IsSupported"),
                    LastError = (delegate* unmanaged<int>)NativeLibrary.GetExport(handle, "PhoneCamVCam_LastError"),
                    GetLastErrorText = (delegate* unmanaged<char*, uint, uint>)NativeLibrary.GetExport(handle, "PhoneCamVCam_GetLastErrorText"),
                    SetSharedNamespace = (delegate* unmanaged<char*, void>)NativeLibrary.GetExport(handle, "PhoneCamVCam_SetSharedNamespace"),
                };
                return _api;
            }
            catch (EntryPointNotFoundException)
            {
                NativeLibrary.Free(handle);
                error = $"{DllFileName} ma niezgodną wersję – zainstaluj PhoneCam ponownie.";
                return null;
            }
        }
    }
}
