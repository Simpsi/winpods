using System.Windows.Input;
using WinPods.App.Native;
using WinPods.App.Resources;

namespace WinPods.App.Services;

/// <summary>
/// A global keyboard shortcut: modifiers plus one key, e.g. Ctrl+Alt+N. <see cref="ToString"/> is the stored form
/// ("Ctrl+Alt+N", the key as a <see cref="Key"/> name, so it survives keyboard layout changes);
/// <see cref="DisplayText"/> is the label for people ("Ctrl + Alt + N", the key as printed on the current layout, the
/// modifier and named keys in the UI language: "Strg + Alt + N" in German, as printed on German keyboards).
/// </summary>
public readonly record struct HotkeyGesture(ModifierKeys Modifiers, Key Key)
{
    private const ModifierKeys RequiredModifiers = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows;

    /// <summary>Ctrl+Alt+N: free in Windows and common apps, and N for "noise".</summary>
    public static HotkeyGesture DefaultNoiseControl { get; } = new(ModifierKeys.Control | ModifierKeys.Alt, Key.N);

    /// <summary>Ctrl, Alt or Windows is part of it: a key with Shift alone (or nothing) would be taken from typing.</summary>
    public bool HasRequiredModifier => (Modifiers & RequiredModifiers) != 0;

    public bool IsValid => HasRequiredModifier && Key != Key.None && !IsModifierKey(Key);

    /// <summary>"Ctrl + Alt + N".</summary>
    public string DisplayText => ModifiersText(Modifiers) + KeyName(Key);

    public static bool IsModifierKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    /// <summary>The modifiers in display order, each followed by " + " ("Ctrl + Alt + "); empty for none.</summary>
    public static string ModifiersText(ModifierKeys modifiers)
    {
        var text = string.Empty;
        if (modifiers.HasFlag(ModifierKeys.Windows))
            text += L.Get("Key_Win") + " + ";
        if (modifiers.HasFlag(ModifierKeys.Control))
            text += L.Get("Key_Ctrl") + " + ";
        if (modifiers.HasFlag(ModifierKeys.Alt))
            text += L.Get("Key_Alt") + " + ";
        if (modifiers.HasFlag(ModifierKeys.Shift))
            text += L.Get("Key_Shift") + " + ";
        return text;
    }

    /// <summary>"Ctrl+Alt+N" (stored form, see <see cref="TryParse"/>).</summary>
    public override string ToString()
    {
        var text = string.Empty;
        if (Modifiers.HasFlag(ModifierKeys.Windows))
            text += "Win+";
        if (Modifiers.HasFlag(ModifierKeys.Control))
            text += "Ctrl+";
        if (Modifiers.HasFlag(ModifierKeys.Alt))
            text += "Alt+";
        if (Modifiers.HasFlag(ModifierKeys.Shift))
            text += "Shift+";
        return text + Key;
    }

    /// <summary>Reads the <see cref="ToString"/> form. False for anything that is not a valid shortcut.</summary>
    public static bool TryParse(string? text, out HotkeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var modifiers = ModifierKeys.None;
        Key? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control":
                    modifiers |= ModifierKeys.Control;
                    break;
                case "alt":
                    modifiers |= ModifierKeys.Alt;
                    break;
                case "shift":
                    modifiers |= ModifierKeys.Shift;
                    break;
                case "win" or "windows":
                    modifiers |= ModifierKeys.Windows;
                    break;
                default:
                    if (key is not null || !Enum.TryParse<Key>(part, ignoreCase: true, out var parsed))
                        return false;
                    key = parsed;
                    break;
            }
        }

        if (key is not { } found)
            return false;
        gesture = new HotkeyGesture(modifiers, found);
        return gesture.IsValid;
    }

    /// <summary>The key's label: letters and digits as printed, punctuation from the current keyboard layout.</summary>
    private static string KeyName(Key key)
    {
        if (key >= Key.A && key <= Key.Z)
            return key.ToString();
        if (key >= Key.D0 && key <= Key.D9)
            return ((int)(key - Key.D0)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (key >= Key.NumPad0 && key <= Key.NumPad9)
            return "Num " + ((int)(key - Key.NumPad0)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (key >= Key.F1 && key <= Key.F24)
            return key.ToString();

        switch (key)
        {
            case Key.Space: return L.Get("Key_Space");
            case Key.Enter: return L.Get("Key_Enter");
            case Key.Tab: return L.Get("Key_Tab");
            case Key.Back: return L.Get("Key_Backspace");
            case Key.Escape: return L.Get("Key_Esc");
            case Key.Insert: return L.Get("Key_Insert");
            case Key.Delete: return L.Get("Key_Delete");
            case Key.Home: return L.Get("Key_Home");
            case Key.End: return L.Get("Key_End");
            case Key.PageUp: return L.Get("Key_PageUp");
            case Key.PageDown: return L.Get("Key_PageDown");
            case Key.Left: return L.Get("Key_Left");
            case Key.Right: return L.Get("Key_Right");
            case Key.Up: return L.Get("Key_Up");
            case Key.Down: return L.Get("Key_Down");
            case Key.Multiply: return "Num *";
            case Key.Add: return "Num +";
            case Key.Subtract: return "Num -";
            case Key.Divide: return "Num /";
            case Key.Decimal: return "Num .";
            case Key.Pause: return L.Get("Key_Pause");
        }

        return LayoutCharacter(key) ?? key.ToString();
    }

    /// <summary>What the key types on the current layout (e.g. "," or "Ö"), or null when it types nothing.</summary>
    private static string? LayoutCharacter(Key key)
    {
        try
        {
            var virtualKey = KeyInterop.VirtualKeyFromKey(key);
            if (virtualKey == 0)
                return null;
            var character = (char)(NativeMethods.MapVirtualKey((uint)virtualKey, NativeMethods.MAPVK_VK_TO_CHAR) & 0xFFFF);
            return character == '\0' || char.IsControl(character) || char.IsWhiteSpace(character)
                ? null
                : char.ToUpperInvariant(character).ToString();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
