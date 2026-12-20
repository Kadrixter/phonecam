using System.Windows;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;

namespace PhoneCam.App.Views;

/// <summary>
/// Pole przechwytujące kombinację klawiszy. Po kliknięciu naciśnij kombinację (np. Ctrl+Alt+C);
/// Backspace/Delete czyści skrót, Esc anuluje. Na czas edycji globalne skróty są wstrzymane.
/// </summary>
public sealed class HotkeyBox : Wpf.Ui.Controls.TextBox
{
    public static readonly DependencyProperty GestureProperty = DependencyProperty.Register(
        nameof(Gesture), typeof(string), typeof(HotkeyBox),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((HotkeyBox)d).ShowGesture()));

    public HotkeyBox()
    {
        // Klasa pochodna nie dostaje niejawnego stylu WPF-UI – bierzemy styl pola tekstowego Fluent.
        SetResourceReference(StyleProperty, typeof(Wpf.Ui.Controls.TextBox));
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        Cursor = Cursors.Hand;
        PlaceholderText = "Kliknij i naciśnij skrót";
        ClearButtonEnabled = false;
        ShowGesture();
    }

    public string Gesture
    {
        get => (string)GetValue(GestureProperty);
        set => SetValue(GestureProperty, value);
    }

    private void ShowGesture() => Text = string.IsNullOrEmpty(Gesture) ? "" : HotkeyGesture.DisplayOf(Gesture);

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        GlobalHotkeys.Current?.SetSuspended(true);
        Text = "Naciśnij kombinację klawiszy...";
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        GlobalHotkeys.Current?.SetSuspended(false);
        ShowGesture();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab)
        {
            e.Handled = false;
            return;
        }
        if (key == Key.Escape)
        {
            Keyboard.ClearFocus();
            return;
        }
        if (key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            Gesture = "";
            Keyboard.ClearFocus();
            return;
        }
        if (HotkeyGesture.IsModifierKey(key) || key is Key.ImeProcessed or Key.DeadCharProcessed) return;
        var mods = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) mods |= ModifierKeys.Windows;
        if (mods == ModifierKeys.None || mods == ModifierKeys.Shift)
        {
            Text = "Dodaj Ctrl, Alt albo Win (np. Ctrl+Alt+C)";
            return;
        }
        Gesture = new HotkeyGesture(mods, key).ToStorageString();
        Keyboard.ClearFocus();
    }
}
