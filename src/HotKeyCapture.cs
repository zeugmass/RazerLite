using System.Windows.Input;

namespace RazerLite;

/// <summary>Ayarlar sayfasinda kisayol yakalama. WPF tuslarini kullandigi icin HotKeys'ten ayridir.</summary>
internal static class HotKeyCapture
{
    /// <summary>
    /// Tus olayindan kisayol uretir. Yalniz degistirici, Esc ve Delete burada ayiklanir.
    /// En az bir degistirici (Ctrl/Alt/Shift/Win) gerekir; tek basina harf global kisayol olamaz.
    /// </summary>
    public static bool TryFromKey(KeyEventArgs e, out HotkeyBinding binding, out string? error)
    {
        binding = new HotkeyBinding();
        error = null;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            or Key.System or Key.None)
        {
            return false;
        }

        uint mods = 0;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= HotKeys.ModControl;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= HotKeys.ModAlt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= HotKeys.ModShift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) mods |= HotKeys.ModWin;

        if (mods == 0)
        {
            error = "Kısayolda Ctrl, Alt, Shift veya Win olmalı.";
            return false;
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0)
        {
            error = "Bu tuş kısayol olarak kullanılamaz.";
            return false;
        }

        binding = new HotkeyBinding { Modifiers = mods, Key = (uint)vk };
        return true;
    }
}
