using System.Runtime.InteropServices;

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

    private readonly IntPtr _hwnd;
    private readonly Action<int> _onProfile;
    private readonly List<int> _registered = new();

    /// <param name="hwnd">WM_HOTKEY'i alan pencere; iletileri HandleMessage'a vermelidir.</param>
    public HotKeys(IntPtr hwnd, Action<int> onProfile)
    {
        _hwnd = hwnd;
        _onProfile = onProfile;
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

            if (RegisterHotKey(_hwnd, BaseId + slot, binding.Modifiers | ModNoRepeat, binding.Key))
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
            UnregisterHotKey(_hwnd, BaseId + slot);
        }

        _registered.Clear();
    }

    /// <returns>Ileti bu sinifa aitse true.</returns>
    public bool HandleMessage(int msg, IntPtr wParam)
    {
        if (msg != WmHotkey)
        {
            return false;
        }

        int slot = wParam.ToInt32() - BaseId;
        if (slot < 1 || slot > Settings.MaxProfiles)
        {
            return false;
        }

        _onProfile(slot);
        return true;
    }

    public void Dispose() => UnregisterAll();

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
