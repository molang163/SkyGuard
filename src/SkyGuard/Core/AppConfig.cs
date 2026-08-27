using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkyGuard.Core;

/// <summary>A single hotkey binding. <see cref="VirtualKey"/> of 0 means "unbound".</summary>
public sealed class HotkeyBinding
{
    public int VirtualKey { get; set; }
    public bool Ctrl { get; set; }
    public bool Shift { get; set; }
    public bool Alt { get; set; }

    public HotkeyBinding() { }

    public HotkeyBinding(int vk, bool ctrl = false, bool shift = false, bool alt = false)
    {
        VirtualKey = vk;
        Ctrl = ctrl;
        Shift = shift;
        Alt = alt;
    }

    [JsonIgnore]
    public bool IsBound => VirtualKey != 0;

    public HotkeyBinding Clone() => new(VirtualKey, Ctrl, Shift, Alt);

    public override string ToString()
    {
        if (!IsBound) return "未绑定";
        var parts = new List<string>(4);
        if (Ctrl) parts.Add("Ctrl");
        if (Shift) parts.Add("Shift");
        if (Alt) parts.Add("Alt");
        parts.Add(KeyNames.Describe(VirtualKey));
        return string.Join(" + ", parts);
    }
}

public sealed class AppConfig
{
    // ---- hotkeys -----------------------------------------------------------

    /// <summary>F8. Unbound in Sky, so it can pass through to the game harmlessly.</summary>
    public HotkeyBinding FreezeKey { get; set; } = new(0x77);

    /// <summary>F7.</summary>
    public HotkeyBinding SlowMotionKey { get; set; } = new(0x76);

    /// <summary>Ctrl+Shift+Backspace. Also registered through RegisterHotKey as a redundant path.</summary>
    public HotkeyBinding PanicKey { get; set; } = new(0x08, ctrl: true, shift: true);

    /// <summary>
    /// Hold mode releases the moment the physical key comes up, which makes the key itself a
    /// dead-man switch. Tap mode runs for the configured duration and is strictly less safe.
    /// </summary>
    public bool FreezeHoldMode { get; set; } = true;

    public bool SlowMotionHoldMode { get; set; } = true;

    // ---- effect tuning -----------------------------------------------------

    /// <summary>Ceiling for a hard freeze. Clamped to <see cref="EffectEngine.AbsoluteMaxFreezeSeconds"/>.</summary>
    public double FreezeMaxSeconds { get; set; } = 2.5;

    /// <summary>
    /// Deliberately short. Dodging one dive needs two or three seconds; a long slow-motion is a
    /// sustained divergence between what the client reports and what the server simulates, and
    /// that pattern is far more conspicuous than a brief gap that looks like ordinary lag.
    /// </summary>
    public double SlowMotionMaxSeconds { get; set; } = 6.0;

    /// <summary>PWM period. 16 ms measured smoothest; worst-case added frame time ≈ off-window + 2 ms.</summary>
    public double SlowMotionPeriodMs { get; set; } = 16.0;

    /// <summary>
    /// Fraction of each period the game is allowed to run.
    ///
    /// The dodge effect is a threshold, not a gradient. Field testing on the real game found 5%
    /// and 8% avoid the collision while 10% does not, putting the edge just under 8% — and 8%
    /// itself is marginal. That is consistent with the engine's per-frame delta clamp: throttle
    /// hard enough that a frame takes longer than the clamp and game time falls behind wall-clock
    /// time; stay under it and the game keeps up and nothing happens at all.
    ///
    /// The default therefore sits with real margin below the edge rather than in the middle of the
    /// range. Margin matters because the crossing point is not a constant: it depends on how much
    /// CPU a frame costs, which varies with the machine and with how busy the scene is. A faster
    /// machine, or an emptier area, needs a smaller fraction to cross the same clamp.
    ///
    /// (The previous 0.25 default was verified to have no effect whatsoever.)
    /// </summary>
    public double SlowMotionRunFraction { get; set; } = 0.05;

    /// <summary>Windows "Efficiency mode" as a free, hitch-free base slowdown under the PWM loop.</summary>
    public bool UseEcoQoS { get; set; } = true;

    // ---- safety ------------------------------------------------------------

    public bool ReleaseWhenGameLosesFocus { get; set; } = true;

    public bool PanicOnEscape { get; set; } = true;

    /// <summary>Set once the user has read and accepted the first-run risk notice.</summary>
    public bool RiskAcknowledged { get; set; }

    /// <summary>
    /// Process names (without .exe) to search for. Configurable because the game ships under
    /// different distributions and install paths; the Steam build, the NetEase build and repacks
    /// have all been seen in different directories.
    /// </summary>
    public List<string> ProcessNames { get; set; } = new() { "Sky" };

    public bool StartMinimized { get; set; }

    // ---- persistence -------------------------------------------------------

    [JsonIgnore]
    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SkyGuard");

    [JsonIgnore]
    public static string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize(json, ConfigJsonContext.Default.AppConfig);
                if (loaded != null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch
        {
            // A corrupt config must never stop the app from starting — fall through to defaults.
        }
        var fresh = new AppConfig();
        fresh.Normalize();
        return fresh;
    }

    private static readonly object SaveGate = new();

    /// <summary>
    /// Writes the config atomically: serialise to a temporary file in the same directory, then
    /// replace. A direct overwrite truncates first, so an interruption mid-write (crash, power
    /// loss, the process being killed) would leave a truncated file that <see cref="Load"/> then
    /// discards — silently resetting the panic hotkey and the risk-acknowledgement flag.
    /// </summary>
    public void Save()
    {
        lock (SaveGate)
        {
            try
            {
                Directory.CreateDirectory(ConfigDirectory);
                string json = JsonSerializer.Serialize(this, ConfigJsonContext.Default.AppConfig);

                string temp = ConfigPath + ".tmp";
                File.WriteAllText(temp, json);

                if (File.Exists(ConfigPath))
                    File.Replace(temp, ConfigPath, null);
                else
                    File.Move(temp, ConfigPath);
            }
            catch
            {
                // Losing settings is annoying; crashing while the game is frozen is not acceptable.
            }
        }
    }

    /// <summary>Clamps everything to a range that cannot hurt the user, whatever the file said.</summary>
    public void Normalize()
    {
        FreezeMaxSeconds = Math.Clamp(FreezeMaxSeconds, 0.2, EffectEngine.AbsoluteMaxFreezeSeconds);
        SlowMotionMaxSeconds = Math.Clamp(SlowMotionMaxSeconds, 0.5, EffectEngine.AbsoluteMaxSlowMotionSeconds);
        SlowMotionPeriodMs = Math.Clamp(SlowMotionPeriodMs, 8.0, 50.0);
        SlowMotionRunFraction = Math.Clamp(SlowMotionRunFraction, EffectEngine.MinRunFraction, EffectEngine.MaxRunFraction);

        FreezeKey ??= new HotkeyBinding(0x77);
        SlowMotionKey ??= new HotkeyBinding(0x76);
        PanicKey ??= new HotkeyBinding(0x08, ctrl: true, shift: true);

        if (ProcessNames == null || ProcessNames.Count == 0)
            ProcessNames = new List<string> { "Sky" };
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(HotkeyBinding))]
internal partial class ConfigJsonContext : JsonSerializerContext
{
}

internal static class KeyNames
{
    public static string Describe(int vk) => vk switch
    {
        // Mouse buttons carry virtual-key codes too, so they live in the same table as keys.
        0x04 => "鼠标中键",
        0x05 => "鼠标侧键 1（后退）",
        0x06 => "鼠标侧键 2（前进）",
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
        0x25 => "←",
        0x26 => "↑",
        0x27 => "→",
        0x28 => "↓",
        0x2D => "Insert",
        0x2E => "Delete",
        0x5B => "左 Win",
        0x5C => "右 Win",
        0x60 => "小键盘 0",
        0x6A => "小键盘 *",
        0x6B => "小键盘 +",
        0x6D => "小键盘 -",
        0x6E => "小键盘 .",
        0x6F => "小键盘 /",
        0x90 => "NumLock",
        0x91 => "ScrollLock",
        0xA0 or 0xA1 or 0x10 => "Shift",
        0xA2 or 0xA3 or 0x11 => "Ctrl",
        0xA4 or 0xA5 or 0x12 => "Alt",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x61 and <= 0x69 => "小键盘 " + (vk - 0x60),
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        _ => $"0x{vk:X2}",
    };
}
