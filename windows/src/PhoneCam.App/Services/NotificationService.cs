using PhoneCam.App.Infrastructure;
using PhoneCam.Core;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace PhoneCam.App.Services;

public enum NotifyKind { Info, Success, Warning, Error }

/// <summary>
/// Powiadomienia: snackbar w oknie (WPF-UI) oraz dymek z ikony w zasobniku. Bezpieczne z dowolnego wątku.
/// </summary>
public sealed class NotificationService
{
    private readonly SnackbarService _snackbar = new();
    private string? _lastKey;
    private DateTime _lastAt;

    public NotificationService()
    {
        Current = this;
    }

    public static NotificationService? Current { get; private set; }

    /// <summary>Ustawiane przez ikonę w zasobniku: (tytuł, treść, ostrzeżenie).</summary>
    public Action<string, string, bool>? BalloonSink { get; set; }

    /// <summary>Czy okno jest widoczne (gdy nie – ważne komunikaty idą też jako dymek).</summary>
    public Func<bool>? IsWindowVisible { get; set; }

    public void SetPresenter(SnackbarPresenter presenter) => _snackbar.SetSnackbarPresenter(presenter);

    public void Info(string title, string message) => Show(NotifyKind.Info, title, message);
    public void Success(string title, string message) => Show(NotifyKind.Success, title, message);
    public void Warning(string title, string message, bool balloon = false) => Show(NotifyKind.Warning, title, message, balloon);
    public void Error(string title, string message, bool balloon = false) => Show(NotifyKind.Error, title, message, balloon);

    /// <summary>Pokazuje komunikat. <paramref name="balloon"/> = także dymek w zasobniku (zawsze, gdy okno schowane i to ostrzeżenie/błąd).</summary>
    public void Show(NotifyKind kind, string title, string message, bool balloon = false)
    {
        Log.Write(kind switch { NotifyKind.Error => LogLevel.Warn, _ => LogLevel.Info }, "Powiadomienie", $"{title}: {message}");
        Ui.Post(() =>
        {
            // Ten sam komunikat w krótkim odstępie (np. seria błędów) pokazujemy raz.
            string key = $"{kind}|{title}|{message}";
            if (key == _lastKey && DateTime.UtcNow - _lastAt < TimeSpan.FromSeconds(3)) return;
            _lastKey = key;
            _lastAt = DateTime.UtcNow;

            var (appearance, symbol) = kind switch
            {
                NotifyKind.Success => (ControlAppearance.Success, SymbolRegular.CheckmarkCircle24),
                NotifyKind.Warning => (ControlAppearance.Caution, SymbolRegular.Warning24),
                NotifyKind.Error => (ControlAppearance.Danger, SymbolRegular.ErrorCircle24),
                _ => (ControlAppearance.Secondary, SymbolRegular.Info24),
            };
            var timeout = TimeSpan.FromSeconds(kind is NotifyKind.Error or NotifyKind.Warning ? 7 : 4);
            if (_snackbar.GetSnackbarPresenter() != null)
            {
                try { _snackbar.Show(title, message, appearance, new SymbolIcon(symbol), timeout); }
                catch (Exception ex) { Log.Warn("Powiadomienie", "Snackbar nie zadziałał", ex); }
            }
            bool hidden = IsWindowVisible?.Invoke() == false;
            if (balloon || (hidden && kind is NotifyKind.Warning or NotifyKind.Error))
                BalloonSink?.Invoke(title, message, kind is NotifyKind.Warning or NotifyKind.Error);
        });
    }
}
