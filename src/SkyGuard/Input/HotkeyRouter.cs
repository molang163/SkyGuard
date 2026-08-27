using SkyGuard.Core;
using SkyGuard.Native;

namespace SkyGuard.Input;

/// <summary>
/// Translates raw key events into effect requests.
///
/// Modifier state is read with GetAsyncKeyState at the moment the trigger key arrives rather than
/// tracked across events. Tracked modifier state is the classic source of stuck-hotkey bugs: one
/// missed key-up (alt-tab, focus change, hook eviction) and the binding is wrong until restart.
/// </summary>
public sealed class HotkeyRouter
{
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;

    private readonly AppConfig _config;
    private readonly EffectEngine _engine;

    private int _activeHoldKey;

    public event Action<string>? Log;

    public HotkeyRouter(AppConfig config, EffectEngine engine)
    {
        _config = config;
        _engine = engine;
    }

    /// <summary>Set while the user is rebinding a key, so hotkeys do not fire during capture.</summary>
    public volatile bool CaptureMode;

    public void OnKey(KeyEvent evt)
    {
        if (CaptureMode) return;

        if (evt.IsDown)
        {
            // Checked first, and leniently: the panic key must work in whatever state the keyboard
            // happens to be in.
            if (MatchesPanic(evt.VirtualKey))
            {
                _activeHoldKey = 0;
                _engine.PanicResume();          // rescue before logging, never after
                Emit("紧急恢复：已强制恢复游戏。");
                return;
            }

            if (Matches(_config.FreezeKey, evt.VirtualKey))
            {
                Trigger(EffectKind.Freeze, _config.FreezeHoldMode, evt.VirtualKey);
                return;
            }

            if (Matches(_config.SlowMotionKey, evt.VirtualKey))
            {
                Trigger(EffectKind.SlowMotion, _config.SlowMotionHoldMode, evt.VirtualKey);
                return;
            }
        }
        else
        {
            // Releasing the key that started a hold-mode effect ends it. The engine also polls the
            // physical key state itself, so this is the fast path, not the safety net.
            if (_activeHoldKey != 0 && evt.VirtualKey == _activeHoldKey)
            {
                _activeHoldKey = 0;
                _engine.Stop();
            }
        }
    }

    private void Trigger(EffectKind kind, bool holdMode, int vk)
    {
        if (_engine.ActiveKind != EffectKind.None)
        {
            // Pressing a hotkey while an effect runs cancels it rather than stacking a second one.
            _engine.Stop("再次按下热键");
            _activeHoldKey = 0;
            return;
        }

        // Only track the hold key if the engine actually accepted the request. Tracking a declined
        // request would leave a stale key whose release later stops an unrelated effect.
        if (_engine.Request(kind, holdMode ? vk : 0))
            _activeHoldKey = holdMode ? vk : 0;
    }

    private static bool Matches(HotkeyBinding binding, int vk)
    {
        if (!binding.IsBound || binding.VirtualKey != vk) return false;
        return Down(VK_CONTROL) == binding.Ctrl
            && Down(VK_SHIFT) == binding.Shift
            && Down(VK_MENU) == binding.Alt;
    }

    /// <summary>
    /// Deliberately more permissive than <see cref="Matches"/>: it requires the bound modifiers to
    /// be held but tolerates extra ones. Exact equality would mean that a player holding Shift to
    /// sprint could not trigger the rescue — the one binding that must never be conditional.
    /// </summary>
    private bool MatchesPanic(int vk)
    {
        var binding = _config.PanicKey;
        if (!binding.IsBound || binding.VirtualKey != vk) return false;
        if (binding.Ctrl && !Down(VK_CONTROL)) return false;
        if (binding.Shift && !Down(VK_SHIFT)) return false;
        if (binding.Alt && !Down(VK_MENU)) return false;
        return true;
    }

    private static bool Down(int vk) => (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;

    private void Emit(string message)
    {
        try { Log?.Invoke(message); } catch { }
    }
}
