using System.Diagnostics;
using System.Text;

namespace PhoneCam.Core.Connection;

/// <summary>Wynik uruchomienia procesu.</summary>
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Success => !TimedOut && ExitCode == 0;
    public string CombinedOutput => (StdOut + "\n" + StdErr).Trim();
}

/// <summary>
/// Uruchamianie procesów konsolowych bez okna, z limitem czasu i zabiciem drzewa procesów po przekroczeniu.
/// Odczyt wyjścia nie czeka na zamknięcie potoku: adb przy starcie serwera zostawia proces w tle,
/// który dziedziczy uchwyty – czekanie na EOF zawiesiłoby wywołanie.
/// </summary>
public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> args, TimeSpan timeout,
        bool captureOutput = true, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput,
            RedirectStandardInput = false,
            StandardOutputEncoding = captureOutput ? Encoding.UTF8 : null,
            StandardErrorEncoding = captureOutput ? Encoding.UTF8 : null,
            WorkingDirectory = Path.GetDirectoryName(fileName) ?? Environment.CurrentDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        if (!process.Start()) throw new InvalidOperationException($"Nie udało się uruchomić {fileName}");

        Task outTask = Task.CompletedTask, errTask = Task.CompletedTask;
        if (captureOutput)
        {
            outTask = PumpAsync(process.StandardOutput, stdout);
            errTask = PumpAsync(process.StandardError, stderr);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        bool timedOut = false;
        try
        {
            await WaitForExitAsync(process, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { process.Kill(entireProcessTree: true); } catch { /* proces mógł się już zakończyć */ }
            if (!timedOut) throw;
        }

        if (captureOutput)
        {
            // Dajmy chwilę na dociągnięcie reszty wyjścia, ale nie czekajmy na EOF w nieskończoność.
            await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
        }

        string o, e;
        lock (stdout) o = stdout.ToString();
        lock (stderr) e = stderr.ToString();
        int exit = timedOut ? -1 : SafeExitCode(process);
        return new ProcessResult(exit, o, e, timedOut);
    }

    private static async Task WaitForExitAsync(Process p, CancellationToken ct)
    {
        // Process.WaitForExitAsync czeka też na EOF przekierowanych strumieni – tu tego nie chcemy.
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => tcs.TrySetResult();
        if (p.HasExited) tcs.TrySetResult();
        using (ct.Register(() => tcs.TrySetCanceled(ct)))
            await tcs.Task.ConfigureAwait(false);
    }

    private static async Task PumpAsync(StreamReader reader, StringBuilder sb)
    {
        var buf = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                lock (sb) sb.Append(buf, 0, n);
        }
        catch (Exception) { /* potok zamknięty przy zabiciu procesu */ }
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -1; }
    }
}
