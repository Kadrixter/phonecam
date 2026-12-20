using System.Windows;
using System.Windows.Threading;
using PhoneCam.App.Services;
using PhoneCam.Core;
using PhoneCam.Core.Connection;

namespace PhoneCam.App.Infrastructure;

/// <summary>Pomocnicze operacje na wątku UI.</summary>
public static class Ui
{
    private static Dispatcher? Dispatcher => Application.Current?.Dispatcher;

    /// <summary>Wykonuje akcję na wątku UI (asynchronicznie, bez czekania). Bezpieczne z dowolnego wątku.</summary>
    public static void Post(Action action)
    {
        var d = Dispatcher;
        if (d == null || d.HasShutdownStarted) return;
        d.BeginInvoke(() =>
        {
            try { action(); }
            catch (Exception ex)
            {
                Log.Error("UI", "Błąd w obsłudze zdarzenia", ex);
                ReportError(ex);
            }
        });
    }

    /// <summary>Wykonuje funkcję asynchroniczną na wątku UI i zwraca jej wynik.</summary>
    public static Task<T> InvokeAsync<T>(Func<Task<T>> func)
    {
        var d = Dispatcher;
        if (d == null || d.HasShutdownStarted) return Task.FromException<T>(new OperationCanceledException());
        if (d.CheckAccess()) return func();
        return d.InvokeAsync(func).Task.Unwrap();
    }

    /// <summary>Uruchamia zadanie "odpal i zapomnij" – błędy są logowane i pokazywane, nigdy nie wywracają aplikacji.</summary>
    public static async void Run(Func<Task> func, string? context = null)
    {
        try
        {
            await func();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("UI", context ?? "Błąd operacji w tle", ex);
            ReportError(ex);
        }
    }

    /// <summary>Komunikat dla użytkownika z wyjątku (PhoneCamException ma gotowy tekst po polsku).</summary>
    public static string MessageOf(Exception ex) => ex switch
    {
        PhoneCamException p => p.UserMessage,
        AggregateException { InnerException: { } inner } => MessageOf(inner),
        _ => ex.Message,
    };

    public static void ReportError(Exception ex) =>
        NotificationService.Current?.Error("Wystąpił błąd", MessageOf(ex));
}
