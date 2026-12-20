namespace PhoneCam.VCam.Tests;

/// <summary>Lokalizuje zbudowane artefakty natywne (windows\native\x64\Release|Debug).</summary>
internal static class NativeArtifacts
{
    public static string NativeDirectory { get; } = Locate();

    public static string DllPath => Path.Combine(NativeDirectory, "PhoneCamVCam.dll");
    public static string HelperPath => Path.Combine(NativeDirectory, "PhoneCamVCamTest.exe");

    private static string Locate()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string native = Path.Combine(dir.FullName, "native", "x64");
            if (!Directory.Exists(native)) continue;
            // PHONECAM_VCAM_NATIVE_CONFIG=Debug wymusza testy na buildzie Debug (debugowy CRT).
            string? forced = Environment.GetEnvironmentVariable("PHONECAM_VCAM_NATIVE_CONFIG");
            string[] configurations = string.IsNullOrEmpty(forced) ? new[] { "Release", "Debug" } : new[] { forced };
            foreach (var configuration in configurations)
            {
                string candidate = Path.Combine(native, configuration);
                if (File.Exists(Path.Combine(candidate, "PhoneCamVCam.dll")) &&
                    File.Exists(Path.Combine(candidate, "PhoneCamVCamTest.exe")))
                    return candidate;
            }
        }
        throw new InvalidOperationException(
            "Nie znaleziono zbudowanych PhoneCamVCam.dll i PhoneCamVCamTest.exe w windows\\native\\x64\\Release|Debug. " +
            "Zbuduj je najpierw MSBuildem z Visual Studio (patrz komentarz w PhoneCam.VCam.Tests.csproj).");
    }
}
