using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using PhoneCam.Core;

namespace PhoneCam.App.Infrastructure;

/// <summary>
/// Jedna instancja aplikacji: muteks "PhoneCam_SingleInstance" (sprawdzany też przez instalator).
/// Druga instancja przekazuje swoje argumenty pierwszej przez nazwany potok (tylko bieżący użytkownik),
/// a gdy to się nie uda – ustawia nazwany event "PhoneCam_ShowWindow". Pierwsza pokazuje wtedy okno
/// i wykonuje przekazane polecenia (np. --page, --connect).
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string MutexName = "PhoneCam_SingleInstance";
    public const string ShowEventName = "PhoneCam_ShowWindow";
    private const string Tag = "App";

    private static string PipeName => $"PhoneCam_Activate_{Process.GetCurrentProcess().SessionId}";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showEvent;
    private readonly RegisteredWaitHandle? _wait;
    private readonly CancellationTokenSource _cts = new();
    private bool _owned;

    private SingleInstance(Mutex mutex, EventWaitHandle showEvent, Action<string[]> onActivate)
    {
        _mutex = mutex;
        _owned = true;
        _showEvent = showEvent;
        _wait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => onActivate(Array.Empty<string>()), null, Timeout.Infinite, executeOnlyOnce: false);
        _ = Task.Run(() => ListenAsync(onActivate, _cts.Token));
    }

    /// <summary>
    /// Próbuje zostać pierwszą instancją. Zwraca null, gdy aplikacja już działa
    /// (wtedy przekazuje jej <paramref name="args"/> i prosi o pokazanie okna).
    /// <paramref name="onActivate"/> jest wołane z wątku tła.
    /// </summary>
    public static SingleInstance? TryAcquire(IReadOnlyList<string> args, Action<string[]> onActivate)
    {
        var mutex = new Mutex(true, MutexName, out bool createdNew);
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!createdNew)
        {
            bool acquired;
            try
            {
                // Poprzednia instancja mogła paść bez zwolnienia muteksu.
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
            {
                if (!SendArgs(args))
                {
                    try { showEvent.Set(); }
                    catch (Exception ex) { Log.Warn(Tag, "Nie udało się powiadomić działającej instancji", ex); }
                }
                showEvent.Dispose();
                mutex.Dispose();
                return null;
            }
        }
        return new SingleInstance(mutex, showEvent, onActivate);
    }

    private static bool SendArgs(IReadOnlyList<string> args)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(2000);
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', args));
            pipe.Write(bytes);
            pipe.Flush();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"Przekazanie argumentów do działającej instancji nieudane: {ex.Message}");
            return false;
        }
    }

    private async Task ListenAsync(Action<string[]> onActivate, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var readTask = reader.ReadToEndAsync(ct);
                string text = await readTask.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                var args = text.Length == 0 ? Array.Empty<string>() : text.Split('\n');
                onActivate(args);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"Potok aktywacji: {ex.Message}");
                try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _wait?.Unregister(null);
        _showEvent.Dispose();
        if (_owned)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
            _owned = false;
        }
        _mutex.Dispose();

    }
}
