using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PhoneCam.Core.Connection;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace PhoneCam.App.Services;

/// <summary>Okna dialogowe WPF-UI (ContentDialog) w głównym oknie. Wątek UI.</summary>
public sealed class DialogService
{
    private ContentDialogHost? _host;
    private int _open;

    /// <summary>Przed pokazaniem okna (np. pokaż główne okno z zasobnika).</summary>
    public Action? EnsureWindowVisible { get; set; }

    /// <summary>Czy jakieś okno dialogowe jest otwarte (podgląd wideo trzeba wtedy schować – airspace).</summary>
    public bool IsOpen => _open > 0;

    public event Action<bool>? IsOpenChanged;

    public void SetHost(ContentDialogHost host) => _host = host;

    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog, CancellationToken ct)
    {
        EnsureWindowVisible?.Invoke();
        if (_open++ == 0) IsOpenChanged?.Invoke(true);
        try
        {
            return await dialog.ShowAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { dialog.Hide(ContentDialogResult.None); } catch (InvalidOperationException) { }
            return ContentDialogResult.None;
        }
        finally
        {
            if (--_open == 0) IsOpenChanged?.Invoke(false);
        }
    }

    private ContentDialog Create(string title) => new(_host ?? throw new InvalidOperationException("Brak hosta okien dialogowych."))
    {
        Title = title,
        DialogMaxWidth = 520,
    };

    /// <summary>Okno PIN-u. Zwraca PIN albo null (anulowano).</summary>
    public async Task<string?> ShowPinAsync(PairingPrompt prompt, CancellationToken ct)
    {
        var panel = new StackPanel { MinWidth = 380 };
        string name = string.IsNullOrWhiteSpace(prompt.PhoneName) ? "telefon" : prompt.PhoneName;
        panel.Children.Add(new TextBlock
        {
            Text = $"Wpisz 6-cyfrowy PIN widoczny w aplikacji PhoneCam na telefonie „{name}”.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });
        if (!string.IsNullOrWhiteSpace(prompt.PhoneModel))
            panel.Children.Add(Row("Model", prompt.PhoneModel));
        if (!string.IsNullOrWhiteSpace(prompt.PhoneFingerprint))
        {
            panel.Children.Add(new TextBlock { Text = "Odcisk certyfikatu (porównaj z telefonem):", Margin = new Thickness(0, 0, 0, 2) });
            panel.Children.Add(new TextBlock
            {
                Text = SplitFingerprint(prompt.PhoneFingerprint),
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8,
                Margin = new Thickness(0, 0, 0, 12),
            });
        }
        if (!string.IsNullOrWhiteSpace(prompt.ErrorMessage))
        {
            panel.Children.Add(new InfoBar
            {
                Title = "Nie udało się sparować",
                Message = prompt.ErrorMessage,
                Severity = InfoBarSeverity.Error,
                IsOpen = true,
                IsClosable = false,
                Margin = new Thickness(0, 0, 0, 12),
            });
        }
        var box = new TextBox
        {
            PlaceholderText = "000000",
            MaxLength = 6,
            FontSize = 26,
            TextAlignment = TextAlignment.Center,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Icon = new SymbolIcon(SymbolRegular.Key24),
        };
        AutomationProperties_SetId(box, "PinBox");
        panel.Children.Add(box);

        var dialog = Create(prompt.Attempt > 1 ? $"Parowanie – próba {prompt.Attempt}" : "Parowanie z telefonem");
        dialog.Content = panel;
        dialog.PrimaryButtonText = "Połącz";
        dialog.CloseButtonText = "Anuluj";
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.IsPrimaryButtonEnabled = false;
        box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = IsValidPin(box.Text);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && IsValidPin(box.Text))
            {
                e.Handled = true;
                dialog.Hide(ContentDialogResult.Primary);
            }
        };
        dialog.Loaded += (_, _) => box.Focus();
        var result = await ShowAsync(dialog, ct);
        return result == ContentDialogResult.Primary && IsValidPin(box.Text) ? box.Text.Trim() : null;
    }

    /// <summary>Odcisk "AA:BB:..." w dwóch równych wierszach (po 16 bajtów), łatwiej porównać z telefonem.</summary>
    private static string SplitFingerprint(string fp)
    {
        var parts = fp.Split(':');
        if (parts.Length != 32) return fp;
        return string.Join(':', parts.Take(16)) + "\n" + string.Join(':', parts.Skip(16));
    }

    private static bool IsValidPin(string? s) => s != null && s.Trim().Length == 6 && s.Trim().All(char.IsAsciiDigit);

    private static void AutomationProperties_SetId(DependencyObject d, string id) =>
        System.Windows.Automation.AutomationProperties.SetAutomationId(d, id);

    private static FrameworkElement Row(string label, string value)
    {
        var tb = new TextBlock { Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap };
        tb.Inlines.Add(new System.Windows.Documents.Run(label + (value.Length > 0 ? ": " : "")) { Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
        tb.Inlines.Add(new System.Windows.Documents.Run(value));
        return tb;
    }

    /// <summary>Pytanie tak/nie.</summary>
    public async Task<bool> ConfirmAsync(string title, string message, string primary, bool danger = false)
    {
        var dialog = Create(title);
        dialog.Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 };
        dialog.PrimaryButtonText = primary;
        dialog.CloseButtonText = "Anuluj";
        dialog.DefaultButton = ContentDialogButton.Close;
        if (danger) dialog.PrimaryButtonAppearance = ControlAppearance.Danger;
        return await ShowAsync(dialog, CancellationToken.None) == ContentDialogResult.Primary;
    }

    /// <summary>Pole tekstowe w oknie. Zwraca tekst albo null.</summary>
    public async Task<string?> PromptAsync(string title, string label, string initial, string primary = "Zapisz")
    {
        var box = new TextBox { Text = initial, MaxLength = 64 };
        var panel = new StackPanel { MinWidth = 360 };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        var dialog = Create(title);
        dialog.Content = panel;
        dialog.PrimaryButtonText = primary;
        dialog.CloseButtonText = "Anuluj";
        dialog.DefaultButton = ContentDialogButton.Primary;
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(box.Text);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(box.Text))
            {
                e.Handled = true;
                dialog.Hide(ContentDialogResult.Primary);
            }
        };
        dialog.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        var result = await ShowAsync(dialog, CancellationToken.None);
        return result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text) ? box.Text.Trim() : null;
    }
}
