using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace RazerLite;

/// <summary>Tek bir profil kisayolu. Key 0 ise o yuva kayitli degildir.</summary>
public sealed class HotkeyBinding
{
    public uint Modifiers { get; set; }
    public uint Key { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBound => Key != 0;

    public HotkeyBinding Clone() => new() { Modifiers = Modifiers, Key = Key };

    public bool SameAs(HotkeyBinding other) =>
        IsBound && other.IsBound && Modifiers == other.Modifiers && Key == other.Key;
}

/// <summary>
/// Profil 1..5 icin global kisayollar. Pencere gizliyken de calisir.
/// Varsayilan: Ctrl+Alt+1..5.
/// </summary>
internal sealed class HotKeys : IDisposable
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;
    private const int WmHotkey = 0x0312;
    private const int BaseId = 0x5A10;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly HwndSource _source;
    private readonly Action<int> _onProfile;
    private readonly List<int> _registered = new();

    public HotKeys(Window window, Action<int> onProfile)
    {
        _onProfile = onProfile;
        // Pencere henuz gosterilmemis olsa bile (tepside baslatma) HWND olustur.
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        _source = HwndSource.FromHwnd(hwnd)
            ?? throw new InvalidOperationException("Pencere HWND kaynagi alinamadi.");
        _source.AddHook(Hook);
    }

    public static List<HotkeyBinding> Defaults()
    {
        var list = new List<HotkeyBinding>(Settings.MaxProfiles);
        for (int slot = 1; slot <= Settings.MaxProfiles; slot++)
        {
            list.Add(new HotkeyBinding { Modifiers = ModControl | ModAlt, Key = (uint)('0' + slot) });
        }

        return list;
    }

    public static string Label(HotkeyBinding? binding)
    {
        if (binding is null || !binding.IsBound)
        {
            return "Yok";
        }

        var parts = new List<string>(5);
        if ((binding.Modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((binding.Modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((binding.Modifiers & ModShift) != 0) parts.Add("Shift");
        if ((binding.Modifiers & ModWin) != 0) parts.Add("Win");
        parts.Add(KeyName(binding.Key));
        return string.Join("+", parts);
    }

    public static string Label(IReadOnlyList<HotkeyBinding> bindings, int slot)
    {
        int i = slot - 1;
        return i >= 0 && i < bindings.Count ? Label(bindings[i]) : "Yok";
    }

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
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= ModControl;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= ModAlt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= ModShift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) mods |= ModWin;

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

    /// <summary>Kayitli profil sayisi kadar kisayolu kaydeder; basarisiz yuvalari dondurur.</summary>
    public List<int> RegisterAll(IReadOnlyList<HotkeyBinding> bindings, int profileCount)
    {
        UnregisterAll();
        var failed = new List<int>();
        int count = Math.Min(profileCount, bindings.Count);
        for (int slot = 1; slot <= count; slot++)
        {
            var binding = bindings[slot - 1];
            if (!binding.IsBound)
            {
                continue;
            }

            if (RegisterHotKey(_source.Handle, BaseId + slot, binding.Modifiers | ModNoRepeat, binding.Key))
            {
                _registered.Add(slot);
            }
            else
            {
                failed.Add(slot);
            }
        }

        return failed;
    }

    public void UnregisterAll()
    {
        foreach (var slot in _registered)
        {
            UnregisterHotKey(_source.Handle, BaseId + slot);
        }

        _registered.Clear();
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int slot = wParam.ToInt32() - BaseId;
            if (slot >= 1 && slot <= Settings.MaxProfiles)
            {
                _onProfile(slot);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _source.RemoveHook(Hook);
    }

    private static string KeyName(uint vk) => vk switch
    {
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => "Num" + (vk - 0x60),
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x13 => "Pause",
        0x14 => "CapsLock",
        0x1B => "Esc",
        0x20 => "Space",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0x2D => "Insert",
        0x2E => "Delete",
        0x6A => "Num*",
        0x6B => "Num+",
        0x6D => "Num-",
        0x6E => "Num.",
        0x6F => "Num/",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => "VK" + vk,
    };
}
