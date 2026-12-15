using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

internal sealed class Hotkey
{
    private const int MaxFileBytes = 4096;
    private static readonly Dictionary<Keys, string> Names = CreateNames();
    private static readonly Dictionary<string, Keys> Codes = Names.ToDictionary(pair => pair.Value,
        pair => pair.Key, StringComparer.OrdinalIgnoreCase);
    private static readonly Keys[] ModifierKeys = { Keys.ControlKey, Keys.Menu, Keys.ShiftKey, Keys.LWin };
    internal static readonly Hotkey Default = new Hotkey(new[] { Keys.Menu, Keys.C });
    internal readonly Keys[] KeysDown;
    internal readonly string Display;
    internal readonly int Modifiers;
    internal readonly Keys Key;
    internal bool NativeBinding { get { return Key != Keys.None; } }
    internal int NativeModifiers { get { return Modifiers | 0x4000; } }
    internal bool TypingKey { get { return (Modifiers & 11) == 0 && !(Key >= Keys.F1 && Key <= Keys.F24); } }

    private static Dictionary<Keys, string> CreateNames()
    {
        var names = new Dictionary<Keys, string>
        {
            { Keys.ControlKey, "Ctrl" }, { Keys.Menu, "Alt" }, { Keys.ShiftKey, "Shift" }, { Keys.LWin, "Win" },
            { Keys.Back, "Backspace" }, { Keys.Return, "Enter" }, { Keys.Prior, "PageUp" }, { Keys.Next, "PageDown" },
            { Keys.Capital, "CapsLock" }, { Keys.Scroll, "ScrollLock" }, { Keys.Snapshot, "PrintScreen" },
            { Keys.Oemplus, "=" }, { Keys.OemMinus, "-" }, { Keys.Oemcomma, "," }, { Keys.OemPeriod, "." },
            { Keys.Oem1, ";" }, { Keys.Oem2, "/" }, { Keys.Oem3, "\u0060" }, { Keys.Oem4, "[" },
            { Keys.Oem5, "\\" }, { Keys.Oem6, "]" }, { Keys.Oem7, "'" }, { Keys.Oem102, "Oem102" }
        };
        for (Keys key = Keys.A; key <= Keys.Z; key++) names.Add(key, key.ToString());
        for (Keys key = Keys.D0; key <= Keys.D9; key++) names.Add(key, ((int)key - (int)Keys.D0).ToString());
        for (Keys key = Keys.NumPad0; key <= Keys.F24; key++) names.Add(key, key.ToString());
        foreach (var key in new[] { Keys.Tab, Keys.Space, Keys.Insert, Keys.Delete, Keys.Home, Keys.End,
            Keys.Left, Keys.Right, Keys.Up, Keys.Down, Keys.NumLock, Keys.Pause, Keys.Apps, Keys.MediaPlayPause,
            Keys.MediaStop, Keys.MediaNextTrack, Keys.MediaPreviousTrack, Keys.VolumeUp, Keys.VolumeDown, Keys.VolumeMute })
            names.Add(key, key.ToString());
        return names;
    }

    internal static Keys Normalize(Keys key)
    {
        switch (key)
        {
            case Keys.LControlKey: case Keys.RControlKey: return Keys.ControlKey;
            case Keys.LMenu: case Keys.RMenu: return Keys.Menu;
            case Keys.LShiftKey: case Keys.RShiftKey: return Keys.ShiftKey;
            case Keys.RWin: return Keys.LWin;
            default: return key;
        }
    }

    private Hotkey(Keys[] keys)
    {
        var ordinary = keys.Except(ModifierKeys).OrderBy(key => key).ToArray();
        KeysDown = ModifierKeys.Where(keys.Contains).Concat(ordinary).ToArray();
        Display = string.Join("+", KeysDown.Select(key => Names[key]));
        Modifiers = (keys.Contains(Keys.Menu) ? 1 : 0) | (keys.Contains(Keys.ControlKey) ? 2 : 0) |
            (keys.Contains(Keys.ShiftKey) ? 4 : 0) | (keys.Contains(Keys.LWin) ? 8 : 0);
        Key = ordinary.Length == 1 ? ordinary[0] : Keys.None;
    }

    internal bool SameAs(Hotkey other) { return other != null && Display == other.Display; }

    internal static bool TryCapture(IEnumerable<Keys> input, out Hotkey result, out string error)
    {
        result = null;
        error = "无法使用这个按键，请重新录入。";
        var keys = input.Select(Normalize).Distinct().ToArray();
        if (keys.Length == 0 || keys.Any(k => !Names.ContainsKey(k))) return false;
        if ((keys.Contains(Keys.Menu) && keys.Contains(Keys.F4)) ||
            (keys.Contains(Keys.Menu) && keys.Contains(Keys.ControlKey) && keys.Contains(Keys.Delete)) ||
            (keys.Contains(Keys.LWin) && keys.Contains(Keys.L)))
        {
            error = "该组合键由系统使用，请换一个快捷键。";
            return false;
        }
        result = new Hotkey(keys);
        error = null;
        return true;
    }

    internal static bool TryParse(string value, out Hotkey result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxFileBytes) return false;
        var keys = new HashSet<Keys>();
        foreach (string token in value.Split('+'))
        {
            Keys key;
            if (!Codes.TryGetValue(token.Trim(), out key) || !keys.Add(key)) return false;
        }
        string error;
        return TryCapture(keys, out result, out error);
    }

    internal static Hotkey Load(string path)
    {
        try
        {
            Hotkey result;
            if (File.Exists(path) && new FileInfo(path).Length <= MaxFileBytes && TryParse(File.ReadAllText(path), out result)) return result;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Default;
    }

    internal void Save(string path) { VaultFormat.WriteAtomic(path, Encoding.UTF8.GetBytes(Display)); }
}

// Windows registers one ordinary key plus modifiers. For other chords
// check only the configured keys and modifiers, without collecting typed text.
internal sealed class ChordState
{
    private bool held;
    internal bool Pressed(Hotkey shortcut, Func<Keys, bool> down)
    {
        foreach (Keys key in shortcut.KeysDown)
            if (!down(key)) { held = false; return false; }
        int modifiers = (down(Keys.Menu) ? 1 : 0) | (down(Keys.ControlKey) ? 2 : 0) |
            (down(Keys.ShiftKey) ? 4 : 0) | (down(Keys.LWin) ? 8 : 0);
        bool trigger = !held && shortcut.Modifiers == modifiers;
        held = true;
        return trigger;
    }
}
