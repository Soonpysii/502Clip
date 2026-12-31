using AgyClip.Models;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Parses human- and Agent-friendly key chord strings (e.g. "Ctrl+S", "Alt+F4", "Win+R", "Ctrl+Shift+Esc", "Enter")
/// into ordered Win32 virtual-key + Extended flag pairs.
/// </summary>
public static class RemoteKeyChordParser
{
    public static bool TryParseChord(
        string? chord,
        out List<(ushort Vk, bool Extended)> keys,
        out RemoteSpecialShortcut? specialShortcut,
        out string? error)
    {
        keys = new List<(ushort Vk, bool Extended)>();
        specialShortcut = null;
        error = null;

        if (string.IsNullOrWhiteSpace(chord))
        {
            error = "Key chord cannot be empty.";
            return false;
        }

        var parts = chord!.Split('+')
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();

        if (parts.Length == 0)
        {
            error = "Key chord cannot be empty.";
            return false;
        }

        // Preserve LockWorkStation fast path for Win+L (SendInput cannot lock the desktop directly).
        if (parts.Length == 2 && IsWinModifier(parts[0]) && string.Equals(parts[1], "L", StringComparison.OrdinalIgnoreCase))
        {
            specialShortcut = RemoteSpecialShortcut.WinL;
            return true;
        }

        foreach (string part in parts)
        {
            if (!TryParseSingleKey(part, out ushort vk, out bool extended))
            {
                error = $"Unknown key token: '{part}'.";
                keys.Clear();
                return false;
            }
            keys.Add((vk, extended));
        }

        return true;
    }

    public static bool TryParseSingleKey(string? token, out ushort vk, out bool extended)
    {
        vk = 0;
        extended = false;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        string t = token!.Trim();
        string upper = t.ToUpperInvariant();

        switch (upper)
        {
            // Modifiers
            case "CTRL":
            case "CONTROL":
            case "LCTRL":
            case "LCONTROL":
                vk = 0xA2; return true;
            case "RCTRL":
            case "RCONTROL":
                vk = 0xA3; extended = true; return true;
            case "SHIFT":
            case "LSHIFT":
                vk = 0xA0; return true;
            case "RSHIFT":
                vk = 0xA1; return true;
            case "ALT":
            case "MENU":
            case "LALT":
            case "LMENU":
                vk = 0xA4; return true;
            case "RALT":
            case "RMENU":
                vk = 0xA5; extended = true; return true;
            case "WIN":
            case "LWIN":
            case "META":
            case "SUPER":
            case "CMD":
                vk = 0x5B; extended = true; return true;
            case "RWIN":
                vk = 0x5C; extended = true; return true;

            // Navigation & editing
            case "ENTER":
            case "RETURN":
                vk = 0x0D; return true;
            case "NUMENTER":
            case "NUMPADENTER":
                vk = 0x0D; extended = true; return true;
            case "ESC":
            case "ESCAPE":
                vk = 0x1B; return true;
            case "TAB":
                vk = 0x09; return true;
            case "SPACE":
            case "SPACEBAR":
                vk = 0x20; return true;
            case "BACK":
            case "BACKSPACE":
            case "BS":
                vk = 0x08; return true;
            case "DEL":
            case "DELETE":
                vk = 0x2E; extended = true; return true;
            case "INS":
            case "INSERT":
                vk = 0x2D; extended = true; return true;
            case "HOME":
                vk = 0x24; extended = true; return true;
            case "END":
                vk = 0x23; extended = true; return true;
            case "PGUP":
            case "PAGEUP":
                vk = 0x21; extended = true; return true;
            case "PGDN":
            case "PAGEDOWN":
                vk = 0x22; extended = true; return true;
            case "UP":
            case "ARROWUP":
                vk = 0x26; extended = true; return true;
            case "DOWN":
            case "ARROWDOWN":
                vk = 0x28; extended = true; return true;
            case "LEFT":
            case "ARROWLEFT":
                vk = 0x25; extended = true; return true;
            case "RIGHT":
            case "ARROWRIGHT":
                vk = 0x27; extended = true; return true;

            // Locks & system keys
            case "CAPSLOCK":
            case "CAPS":
                vk = 0x14; return true;
            case "NUMLOCK":
                vk = 0x90; extended = true; return true;
            case "SCROLLLOCK":
                vk = 0x91; return true;
            case "PRINTSCREEN":
            case "PRTSC":
            case "SNAPSHOT":
                vk = 0x2C; extended = true; return true;
            case "PAUSE":
            case "BREAK":
                vk = 0x13; return true;
            case "APPS":
            case "CONTEXT":
                vk = 0x5D; extended = true; return true;

            // Punctuation (US layout OEM keys)
            case "-":
            case "MINUS":
                vk = 0xBD; return true;
            case "=":
            case "EQUALS":
            case "PLUS":
                vk = 0xBB; return true;
            case "[":
            case "LBRACKET":
                vk = 0xDB; return true;
            case "]":
            case "RBRACKET":
                vk = 0xDD; return true;
            case "\\":
            case "BACKSLASH":
                vk = 0xDC; return true;
            case ";":
            case "SEMICOLON":
                vk = 0xBA; return true;
            case "'":
            case "QUOTE":
                vk = 0xDE; return true;
            case ",":
            case "COMMA":
                vk = 0xBC; return true;
            case ".":
            case "PERIOD":
                vk = 0xBE; return true;
            case "/":
            case "SLASH":
                vk = 0xBF; return true;
            case "`":
            case "BACKTICK":
            case "GRAVE":
            case "TILDE":
                vk = 0xC0; return true;

            // Numpad operators
            case "NUMMULTIPLY":
            case "MULTIPLY":
                vk = 0x6A; return true;
            case "NUMADD":
            case "ADD":
                vk = 0x6B; return true;
            case "NUMSUBTRACT":
            case "SUBTRACT":
                vk = 0x6D; return true;
            case "NUMDECIMAL":
            case "DECIMAL":
                vk = 0x6E; return true;
            case "NUMDIVIDE":
            case "DIVIDE":
                vk = 0x6F; extended = true; return true;
        }

        // Single letter A-Z
        if (upper.Length == 1 && upper[0] >= 'A' && upper[0] <= 'Z')
        {
            vk = upper[0];
            return true;
        }

        // Single digit 0-9
        if (upper.Length == 1 && upper[0] >= '0' && upper[0] <= '9')
        {
            vk = upper[0];
            return true;
        }

        // Function keys F1-F24
        if (upper.StartsWith("F", StringComparison.Ordinal) &&
            int.TryParse(upper.Substring(1), out int fNum) &&
            fNum >= 1 && fNum <= 24)
        {
            vk = (ushort)(0x70 + (fNum - 1));
            return true;
        }

        // Numpad digits Num0-Num9 / Numpad0-Numpad9
        string? numSuffix = upper.StartsWith("NUMPAD", StringComparison.Ordinal)
            ? upper.Substring(6)
            : upper.StartsWith("NUM", StringComparison.Ordinal)
                ? upper.Substring(3)
                : null;
        if (numSuffix is { Length: 1 } && numSuffix[0] >= '0' && numSuffix[0] <= '9')
        {
            vk = (ushort)(0x60 + (numSuffix[0] - '0'));
            return true;
        }

        return false;
    }

    public static List<(ushort Vk, ushort Scan, RemoteKeyFlags Flags)> BuildChordEvents(
        IReadOnlyList<(ushort Vk, bool Extended)> keys)
    {
        var events = new List<(ushort Vk, ushort Scan, RemoteKeyFlags Flags)>(keys.Count * 2);
        for (int i = 0; i < keys.Count; i++)
        {
            var flags = keys[i].Extended ? RemoteKeyFlags.Extended : RemoteKeyFlags.None;
            events.Add((keys[i].Vk, 0, flags));
        }
        for (int i = keys.Count - 1; i >= 0; i--)
        {
            var flags = RemoteKeyFlags.KeyUp | (keys[i].Extended ? RemoteKeyFlags.Extended : RemoteKeyFlags.None);
            events.Add((keys[i].Vk, 0, flags));
        }
        return events;
    }

    private static bool IsWinModifier(string token) =>
        token.Equals("win", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("lwin", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("rwin", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("meta", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("super", StringComparison.OrdinalIgnoreCase);
}
