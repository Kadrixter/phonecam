using System.Diagnostics;
using System.Text;

namespace PhoneCam.VCam.Tests;

/// <summary>
/// Uruchamia PhoneCamVCamTest.exe, który ładuje PhoneCamVCam.dll bez rejestracji i gra rolę
/// Frame Servera (Start, RequestSample...). Komunikacja liniami przez stdin/stdout.
/// </summary>
internal sealed class MediaSourceHost : IDisposable
{
    private static readonly TimeSpan LineTimeout = TimeSpan.FromSeconds(20);
    private readonly Process _process;
    private readonly StringBuilder _transcript = new();

    public string SharedNamespace { get; }
    public string NoSignalLine { get; private set; } = string.Empty;

    public MediaSourceHost(int mediaTypeIndex)
    {
        // Unikalny prefiks w przestrzeni Local\ – test nie potrzebuje SeCreateGlobalPrivilege
        // i nie koliduje z prawdziwą kamerą ani z innymi testami.
        SharedNamespace = $@"Local\PcVCamTest_{Guid.NewGuid():N}_";
        var info = new ProcessStartInfo(NativeArtifacts.HelperPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(NativeArtifacts.DllPath);
        info.ArgumentList.Add(SharedNamespace);
        info.ArgumentList.Add(mediaTypeIndex.ToString());
        _process = Process.Start(info) ?? throw new InvalidOperationException("Nie uruchomiono PhoneCamVCamTest.exe");

        Expect("EXPORTS OK");
        Expect("DESCRIPTORS OK");
        NoSignalLine = Expect("NOSIGNAL OK");
        Expect("READY");
    }

    public string Transcript => _transcript.ToString();

    /// <summary>Pobiera kolejną próbkę ze źródła i zwraca jej ciasne NV12.</summary>
    public byte[] PullFrame(out int width, out int height)
    {
        string file = Path.Combine(Path.GetTempPath(), $"phonecam-vcam-{Guid.NewGuid():N}.nv12");
        try
        {
            _process.StandardInput.WriteLine($"DUMP {file}");
            _process.StandardInput.Flush();
            string[] parts = Expect("DUMPED").Split(' ');
            width = int.Parse(parts[1]);
            height = int.Parse(parts[2]);
            Assert.True(long.Parse(parts[3]) > 0, "Czas próbki musi być dodatni");
            return File.ReadAllBytes(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Pause/Stop/Shutdown + kontrola DllCanUnloadNow po stronie pomocnika.</summary>
    public void Quit()
    {
        _process.StandardInput.WriteLine("QUIT");
        _process.StandardInput.Flush();
        Expect("BYE");
        Assert.True(_process.WaitForExit(10_000), "Pomocnik nie zakończył się");
        Assert.Equal(0, _process.ExitCode);
    }

    private string Expect(string prefix)
    {
        var task = _process.StandardOutput.ReadLineAsync();
        if (!task.Wait(LineTimeout))
            throw new Xunit.Sdk.XunitException($"Brak odpowiedzi '{prefix}' od pomocnika. Dotychczas:\n{Transcript}");
        string? line = task.Result;
        if (line == null)
        {
            string stderr = _process.StandardError.ReadToEnd();
            throw new Xunit.Sdk.XunitException($"Pomocnik zakończył się przed '{prefix}'. Wyjście:\n{Transcript}\n{stderr}");
        }
        _transcript.AppendLine(line);
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
            throw new Xunit.Sdk.XunitException($"Oczekiwano '{prefix}', otrzymano '{line}'. Wyjście:\n{Transcript}");
        return line;
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill();
                _process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        _process.Dispose();
    }
}
