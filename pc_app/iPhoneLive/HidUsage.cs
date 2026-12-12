namespace IPhoneLive;

/// <summary>PC keyboard scan codes (set 1, as Windows reports them) to USB HID usages, and
/// characters to (usage, modifiers) for typing text. HID sends key POSITIONS: the letter
/// that appears is decided by the keyboard layout set on the iPhone.</summary>
internal static class HidUsage
{
    public const byte LeftCtrl = 0xE0, LeftShift = 0xE1, LeftAlt = 0xE2, LeftGui = 0xE3;
    public const byte RightCtrl = 0xE4, RightShift = 0xE5, RightAlt = 0xE6, RightGui = 0xE7;
    public const byte Ctrl = 0x01, Shift = 0x02, Alt = 0x04, Gui = 0x08;

    /// <summary>Highest usage the board's report map accepts in the key array.</summary>
    public const byte MaxKeyUsage = 0x65;

    private static readonly Dictionary<int, byte> ScanToUsage = new()
    {
        [0x01] = 0x29, [0x02] = 0x1E, [0x03] = 0x1F, [0x04] = 0x20, [0x05] = 0x21, [0x06] = 0x22, [0x07] = 0x23,
        [0x08] = 0x24, [0x09] = 0x25, [0x0A] = 0x26, [0x0B] = 0x27, [0x0C] = 0x2D, [0x0D] = 0x2E, [0x0E] = 0x2A,
        [0x0F] = 0x2B, [0x10] = 0x14, [0x11] = 0x1A, [0x12] = 0x08, [0x13] = 0x15, [0x14] = 0x17, [0x15] = 0x1C,
        [0x16] = 0x18, [0x17] = 0x0C, [0x18] = 0x12, [0x19] = 0x13, [0x1A] = 0x2F, [0x1B] = 0x30, [0x1C] = 0x28,
        [0x1D] = LeftCtrl, [0x1E] = 0x04, [0x1F] = 0x16, [0x20] = 0x07, [0x21] = 0x09, [0x22] = 0x0A, [0x23] = 0x0B,
        [0x24] = 0x0D, [0x25] = 0x0E, [0x26] = 0x0F, [0x27] = 0x33, [0x28] = 0x34, [0x29] = 0x35, [0x2A] = LeftShift,
        [0x2B] = 0x31, [0x2C] = 0x1D, [0x2D] = 0x1B, [0x2E] = 0x06, [0x2F] = 0x19, [0x30] = 0x05, [0x31] = 0x11,
        [0x32] = 0x10, [0x33] = 0x36, [0x34] = 0x37, [0x35] = 0x38, [0x36] = RightShift, [0x37] = 0x55,
        [0x38] = LeftAlt, [0x39] = 0x2C, [0x3A] = 0x39, [0x3B] = 0x3A, [0x3C] = 0x3B, [0x3D] = 0x3C, [0x3E] = 0x3D,
        [0x3F] = 0x3E, [0x40] = 0x3F, [0x41] = 0x40, [0x42] = 0x41, [0x43] = 0x42, [0x44] = 0x43, [0x45] = 0x53,
        [0x46] = 0x47, [0x47] = 0x5F, [0x48] = 0x60, [0x49] = 0x61, [0x4A] = 0x56, [0x4B] = 0x5C, [0x4C] = 0x5D,
        [0x4D] = 0x5E, [0x4E] = 0x57, [0x4F] = 0x59, [0x50] = 0x5A, [0x51] = 0x5B, [0x52] = 0x62, [0x53] = 0x63,
        [0x56] = 0x64, [0x57] = 0x44, [0x58] = 0x45,
        // extended (E0) keys: scan | 0x100
        [0x11C] = 0x58, [0x11D] = RightCtrl, [0x135] = 0x54, [0x137] = 0x46, [0x138] = RightAlt, [0x147] = 0x4A,
        [0x148] = 0x52, [0x149] = 0x4B, [0x14B] = 0x50, [0x14D] = 0x4F, [0x14F] = 0x4D, [0x150] = 0x51,
        [0x151] = 0x4E, [0x152] = 0x49, [0x153] = 0x4C, [0x15B] = LeftGui, [0x15C] = RightGui, [0x15D] = 0x65,
    };

    public static byte FromScanCode(int scan, bool extended) =>
        ScanToUsage.TryGetValue(scan | (extended ? 0x100 : 0), out var u) ? u : (byte)0;

    public static bool IsModifier(byte usage) => usage >= 0xE0 && usage <= 0xE7;
    public static byte ModifierBit(byte usage) => (byte)(1 << (usage - 0xE0));

    public static readonly Dictionary<string, byte> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x28, ["esc"] = 0x29, ["backspace"] = 0x2A, ["tab"] = 0x2B, ["space"] = 0x2C,
        ["right"] = 0x4F, ["left"] = 0x50, ["down"] = 0x51, ["up"] = 0x52, ["home"] = 0x4A, ["end"] = 0x4D,
        ["pageup"] = 0x4B, ["pagedown"] = 0x4E, ["delete"] = 0x4C,
    };

    // Turkish Q: Windows KBDTUQ key positions. Not verified on the iPhone "Turkish Q" layout.
    private static readonly Dictionary<char, (byte, byte)> Trq = new()
    {
        ['0'] = (0x27, 0), ['\n'] = (0x28, 0), ['\t'] = (0x2B, 0), [' '] = (0x2C, 0),
        ['ı'] = (0x0C, 0), ['I'] = (0x0C, Shift), ['i'] = (0x34, 0), ['İ'] = (0x34, Shift),
        ['ğ'] = (0x2F, 0), ['Ğ'] = (0x2F, Shift), ['ü'] = (0x30, 0), ['Ü'] = (0x30, Shift),
        ['ş'] = (0x33, 0), ['Ş'] = (0x33, Shift), ['ö'] = (0x36, 0), ['Ö'] = (0x36, Shift),
        ['ç'] = (0x37, 0), ['Ç'] = (0x37, Shift), ['.'] = (0x38, 0), [':'] = (0x38, Shift),
        [','] = (0x31, 0), [';'] = (0x31, Shift), ['*'] = (0x2D, 0), ['?'] = (0x2D, Shift),
        ['-'] = (0x2E, 0), ['_'] = (0x2E, Shift), ['"'] = (0x35, 0),
        ['!'] = (0x1E, Shift), ['\''] = (0x1F, Shift), ['^'] = (0x20, Shift), ['+'] = (0x21, Shift),
        ['%'] = (0x22, Shift), ['&'] = (0x23, Shift), ['/'] = (0x24, Shift), ['('] = (0x25, Shift),
        [')'] = (0x26, Shift), ['='] = (0x27, Shift),
    };

    private const string UsPlain = "-=[]\\;'`,./";
    private const string UsShifted = "_+{}|:\"~<>?";
    private static readonly byte[] UsCodes = { 0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38 };

    /// <summary>Character to (usage, modifiers) in the given layout ("us" or "trq"), or null.</summary>
    public static (byte usage, byte mods)? FromChar(char c, string layout)
    {
        if (layout == "trq" && Trq.TryGetValue(c, out var t)) return t;
        if (c >= 'a' && c <= 'z') return ((byte)(0x04 + c - 'a'), 0);
        if (c >= 'A' && c <= 'Z') return ((byte)(0x04 + c - 'A'), Shift);
        if (c >= '1' && c <= '9') return ((byte)(0x1E + c - '1'), 0);
        if (layout == "trq") return null;
        switch (c)
        {
            case '0': return (0x27, 0);
            case '\n': return (0x28, 0);
            case '\t': return (0x2B, 0);
            case ' ': return (0x2C, 0);
        }
        int i = UsPlain.IndexOf(c);
        if (i >= 0) return (UsCodes[i], 0);
        i = UsShifted.IndexOf(c);
        if (i >= 0) return (UsCodes[i], Shift);
        i = "!@#$%^&*()".IndexOf(c);
        if (i >= 0) return ((byte)(i == 9 ? 0x27 : 0x1E + i), Shift);
        return null;
    }

    /// <summary>"cmd+h", "esc", "cmd+space" -> (modifiers, usage).</summary>
    public static (byte mods, byte usage) ParseCombo(string combo)
    {
        var parts = combo.ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) throw new ArgumentException("empty key");
        byte mods = 0;
        foreach (var p in parts[..^1])
        {
            mods |= p switch
            {
                "cmd" or "gui" or "win" => Gui,
                "ctrl" => Ctrl,
                "alt" or "opt" => Alt,
                "shift" => Shift,
                _ => throw new ArgumentException($"unknown modifier '{p}'"),
            };
        }
        var last = parts[^1];
        if (Named.TryGetValue(last, out var u)) return (mods, u);
        if (last.Length == 1 && FromChar(last[0], "us") is { } k) return ((byte)(mods | k.mods), k.usage);
        throw new ArgumentException($"unknown key '{last}'");
    }
}
