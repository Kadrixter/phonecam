using PhoneCam.Core;

namespace PhoneCam.Media;

/// <summary>Uruchamia zadanie asynchroniczne w puli wątków i loguje ewentualny błąd (bez blokowania wołającego).</summary>
internal static class AsyncRunner
{
    public static void FireAndForget(Func<Task> action, string tag, string errorMessage)
    {
        _ = Task.Run(async () =>
        {
            try { await action().ConfigureAwait(false); }
            catch (Exception ex) { Log.Warn(tag, errorMessage, ex); }
        });
    }
}
