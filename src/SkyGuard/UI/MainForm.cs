using System.Diagnostics;
using SkyGuard.Core;
using SkyGuard.Input;
using SkyGuard.Native;

namespace SkyGuard.UI;

public sealed class MainForm : Form
{
    private const int PanicHotkeyId = 0xA17;

    private readonly AppConfig _config;
    private readonly LowLevelInputHook _hook;
    private readonly System.Windows.Forms.Timer _gamePoller;
    private readonly System.Windows.Forms.Timer _saveDebounce;

    private ProcessSuspender? _suspender;
    private EffectEngine? _engine;
    private HotkeyRouter? _router;
    private Process? _guardian;
    private int _attachedPid;

    // UI
    private Label _statusPill = null!;
    private Label _gameLine = null!;
    private Label _protectionLine = null!;
    private Button _freezeKeyButton = null!;
    private Button _slowKeyButton = null!;
    private Button _panicKeyButton = null!;
    private CheckBox _freezeHold = null!;
    private CheckBox _slowHold = null!;
    private NumericUpDown _freezeSeconds = null!;
    private NumericUpDown _slowSeconds = null!;
    private TrackBar _speedSlider = null!;
    private Label _speedLabel = null!;
    private Label _windowLabel = null!;
    private NumericUpDown _periodMs = null!;
    private CheckBox _ecoCheck = null!;
    private CheckBox _focusCheck = null!;
    private CheckBox _escCheck = null!;
    private ListBox _log = null!;

    private HotkeyBinding? _captureTarget;
    private Button? _captureButton;
    private string _captureOriginalText = string.Empty;

    public MainForm()
    {
        _config = AppConfig.Load();

        Text = "SkyGuard";
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
        Font = Theme.UiFont();
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(560, 560);
        Size = new Size(600, 800);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = false;

        BuildUi();

        _hook = new LowLevelInputHook();
        _hook.KeyChanged += OnHookKey;
        _hook.Log += message => PostToUi(() => AppendLog(message));

        Program.EmergencyResume = () =>
        {
            try { _engine?.PanicResume(); } catch { }
            try { _suspender?.ForceResume(); } catch { }
        };

        _gamePoller = new System.Windows.Forms.Timer { Interval = 2000 };
        _gamePoller.Tick += (_, _) => PollGame();

        // Coalesces the flood of writes a slider drag would otherwise produce.
        _saveDebounce = new System.Windows.Forms.Timer { Interval = 700 };
        _saveDebounce.Tick += (_, _) =>
        {
            _saveDebounce!.Stop();
            _config.Normalize();
            _config.Save();
        };

        Shown += (_, _) =>
        {
            // Declining the notice closes the form. Anything after this point would run during
            // teardown, so the poller must not be started and the first poll must not happen.
            if (!_config.RiskAcknowledged && !ShowRiskDialog()) return;
            _gamePoller.Start();
            PollGame();
        };
    }

    // ------------------------------------------------------------------ UI construction

    private void BuildUi()
    {
        var scroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(16, 16, 16, 8),
            BackColor = Theme.Background,
        };

        // One 100%-wide column: every card gets the full width and AutoSize resolves height only.
        var stack = new TableLayoutPanel
        {
            ColumnCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        void AddRow(Control control)
        {
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(control, 0, stack.RowCount);
            stack.RowCount++;
        }

        AddRow(BuildHeader());
        AddRow(BuildStatusCard());
        AddRow(BuildFreezeCard());
        AddRow(BuildSlowMotionCard());
        AddRow(BuildSafetyCard());
        AddRow(BuildLogCard());

        scroll.Controls.Add(stack);
        Controls.Add(scroll);
        Controls.Add(BuildFooter());
    }

    private Control BuildHeader()
    {
        var panel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 14),
        };

        var title = Theme.MakeLabel("SkyGuard", 16f, FontStyle.Bold);
        title.Margin = new Padding(0, 0, 0, 2);
        var subtitle = Theme.MakeLabel("用操作系统的进程调度，复刻 iOS 的冻结与慢放", 9f, FontStyle.Regular, Theme.TextMuted);
        subtitle.Margin = new Padding(1, 0, 0, 0);

        panel.Controls.Add(title);
        panel.Controls.Add(subtitle);
        return panel;
    }

    private Control BuildStatusCard()
    {
        var (card, body) = Theme.MakeCard("游戏状态");

        _statusPill = Theme.MakeLabel("正在查找游戏…", 10f, FontStyle.Bold, Theme.Warn);
        _gameLine = Theme.MakeWrapLabel("—", 8.5f, Theme.TextMuted);
        _protectionLine = Theme.MakeWrapLabel("—", 8.5f, Theme.TextMuted);

        var refresh = Theme.MakeButton("重新检测");
        refresh.Width = 100;
        refresh.Click += (_, _) => PollGame();

        body.Controls.Add(_statusPill);
        body.Controls.Add(_gameLine);
        body.Controls.Add(_protectionLine);
        body.Controls.Add(Theme.Row(refresh));
        return card;
    }

    private Control BuildFreezeCard()
    {
        var (card, body) = Theme.MakeCard(
            "冻结",
            "完全挂起游戏进程，等价于 iOS 上把 App 切到后台。游戏内时间完全静止。");

        _freezeKeyButton = Theme.MakeHotkeyButton(_config.FreezeKey.ToString());
        _freezeKeyButton.Click += (_, _) => BeginCapture(_config.FreezeKey, _freezeKeyButton);

        _freezeHold = Theme.MakeCheck("按住生效（松手立即恢复，更安全）", _config.FreezeHoldMode);
        _freezeHold.CheckedChanged += (_, _) => { _config.FreezeHoldMode = _freezeHold.Checked; Save(); };

        _freezeSeconds = MakeNumeric(0.2m, (decimal)EffectEngine.AbsoluteMaxFreezeSeconds, 0.1m, (decimal)_config.FreezeMaxSeconds);
        _freezeSeconds.ValueChanged += (_, _) => { _config.FreezeMaxSeconds = (double)_freezeSeconds.Value; Save(); };

        body.Controls.Add(Theme.Row(Theme.MakeLabel("快捷键"), _freezeKeyButton));
        body.Controls.Add(_freezeHold);
        body.Controls.Add(Theme.Row(
            Theme.MakeLabel("最长时间"), _freezeSeconds, Theme.MakeLabel("秒", 9f, FontStyle.Regular, Theme.TextMuted)));
        body.Controls.Add(Theme.MakeWrapLabel(
            $"上限 {EffectEngine.AbsoluteMaxFreezeSeconds:0.0} 秒：超过约 5 秒 Windows 会给游戏画上「无响应」的幽灵窗口，而那个窗口的关闭按钮点了会直接关掉游戏。",
            8f, Theme.TextMuted));
        return card;
    }

    private Control BuildSlowMotionCard()
    {
        var (card, body) = Theme.MakeCard(
            "慢放",
            "高频交替挂起与恢复，把帧率压低。引擎的单帧时长钳制会让游戏内时间变慢——和 iOS 上看到的慢动作同一个原理。");

        _slowKeyButton = Theme.MakeHotkeyButton(_config.SlowMotionKey.ToString());
        _slowKeyButton.Click += (_, _) => BeginCapture(_config.SlowMotionKey, _slowKeyButton);

        _slowHold = Theme.MakeCheck("按住生效（松手立即恢复，更安全）", _config.SlowMotionHoldMode);
        _slowHold.CheckedChanged += (_, _) => { _config.SlowMotionHoldMode = _slowHold.Checked; Save(); };

        // Ticks are half percentage points, hence the /200 conversions: the whole usable band on
        // the real game is roughly 1%–8%, and whole-percent steps would give it only eight
        // positions. The range stops at 20% rather than 95% because everything above the threshold
        // is a false work zone — the frame rate drops, so the player pays in choppiness, audio and
        // input lag, while the slow-motion effect is exactly zero. 20% leaves headroom for slower
        // machines, where a frame costs more CPU and the clamp is crossed at a higher fraction.
        //
        // Value is clamped rather than assigned raw: config.json is user-editable, and TrackBar's
        // setter throws if the value falls outside the range, which would crash during construction.
        _speedSlider = new TrackBar
        {
            Minimum = (int)Math.Round(EffectEngine.MinRunFraction * 200),
            Maximum = 40,
            TickFrequency = 2,
            SmallChange = 1,
            LargeChange = 2,
            Width = 340,
            BackColor = Theme.Surface,
        };
        _speedSlider.Value = Math.Clamp(
            (int)Math.Round(_config.SlowMotionRunFraction * 200), _speedSlider.Minimum, _speedSlider.Maximum);
        _speedLabel = Theme.MakeLabel("", 9f, FontStyle.Bold, Theme.Accent);
        _speedSlider.ValueChanged += (_, _) =>
        {
            _config.SlowMotionRunFraction = _speedSlider.Value / 200.0;
            UpdateSpeedLabel();
            Save();
        };
        UpdateSpeedLabel();

        _slowSeconds = MakeNumeric(0.5m, (decimal)EffectEngine.AbsoluteMaxSlowMotionSeconds, 0.5m, (decimal)_config.SlowMotionMaxSeconds);
        _slowSeconds.ValueChanged += (_, _) => { _config.SlowMotionMaxSeconds = (double)_slowSeconds.Value; Save(); };

        _periodMs = MakeNumeric(8m, 50m, 1m, (decimal)_config.SlowMotionPeriodMs, decimals: 0);
        _periodMs.ValueChanged += (_, _) => { _config.SlowMotionPeriodMs = (double)_periodMs.Value; UpdateWindowLabel(); Save(); };

        _ecoCheck = Theme.MakeCheck("叠加 Windows 效率模式（会抬高临界点，关掉后原本有效的档位可能失效）", _config.UseEcoQoS);
        _ecoCheck.CheckedChanged += (_, _) => { _config.UseEcoQoS = _ecoCheck.Checked; Save(); };

        body.Controls.Add(Theme.Row(Theme.MakeLabel("快捷键"), _slowKeyButton));
        body.Controls.Add(_slowHold);
        body.Controls.Add(Theme.Row(Theme.MakeLabel("速度"), _speedSlider, _speedLabel));
        body.Controls.Add(Theme.Row(
            Theme.MakeLabel("最长时间"), _slowSeconds, Theme.MakeLabel("秒", 9f, FontStyle.Regular, Theme.TextMuted),
            Theme.MakeLabel("   周期"), _periodMs, Theme.MakeLabel("毫秒", 9f, FontStyle.Regular, Theme.TextMuted)));
        _windowLabel = Theme.MakeWrapLabel("", 8f, Theme.TextMuted);
        body.Controls.Add(_windowLabel);
        body.Controls.Add(_ecoCheck);
        body.Controls.Add(Theme.MakeWrapLabel(
            "这是一个阈值效果，不是「越调越慢」。高于临界点时，游戏虽然掉帧，但游戏内时间一点没慢，" +
            "效果精确等于零——你付出了顿挫、爆音和输入延迟，什么也没换到。低于临界点之后才开始真的减速，" +
            "而且越往下减速越强（大致是 临界点 ÷ 当前值 倍）。",
            8f, Theme.TextMuted));
        body.Controls.Add(Theme.MakeWrapLabel(
            "临界点随机器性能和场景繁忙程度变化：机器越快、场景越空，需要的数值越低，别人的数值不能照搬。" +
            "如果当前档位没效果，往左调再试。声音出现爆音是正常的。",
            8f, Theme.TextMuted));
        body.Controls.Add(Theme.MakeWrapLabel(
            "「周期」只影响每次让游戏跑多久、停多久，不改变减速强度——想更慢请调左边的速度，不要加大周期。",
            8f, Theme.TextMuted));
        body.Controls.Add(Theme.MakeWrapLabel(
            "建议短按即用。慢放期间你的客户端和服务器的时间在持续错开，拖得越久这个偏差越明显——" +
            "躲一次俯冲两三秒就够了。",
            8f, Theme.Warn));
        return card;
    }

    private Control BuildSafetyCard()
    {
        var (card, body) = Theme.MakeCard("安全");

        _panicKeyButton = Theme.MakeHotkeyButton(_config.PanicKey.ToString());
        _panicKeyButton.Click += (_, _) => BeginCapture(_config.PanicKey, _panicKeyButton);

        _focusCheck = Theme.MakeCheck("切换到其他窗口时自动恢复", _config.ReleaseWhenGameLosesFocus);
        _focusCheck.CheckedChanged += (_, _) => { _config.ReleaseWhenGameLosesFocus = _focusCheck.Checked; Save(); };

        _escCheck = Theme.MakeCheck("按 Esc 立即恢复", _config.PanicOnEscape);
        _escCheck.CheckedChanged += (_, _) => { _config.PanicOnEscape = _escCheck.Checked; Save(); };

        body.Controls.Add(Theme.Row(Theme.MakeLabel("紧急恢复键"), _panicKeyButton));
        body.Controls.Add(_focusCheck);
        body.Controls.Add(_escCheck);
        body.Controls.Add(Theme.MakeWrapLabel(
            "快捷键支持鼠标中键和两个侧键：点上面的按钮后直接按下侧键即可。左右键不可绑定。" +
            "紧急恢复键建议留给键盘——只有键盘组合才能额外注册一条独立于钩子的系统级热键。",
            8f, Theme.TextMuted));
        return card;
    }

    private Control BuildLogCard()
    {
        var (card, body) = Theme.MakeCard("运行日志");
        _log = new ListBox
        {
            Height = 120,
            Width = 480,
            BackColor = Theme.SurfaceAlt,
            ForeColor = Theme.TextMuted,
            BorderStyle = BorderStyle.None,
            Font = Theme.UiFont(8.5f),
            IntegralHeight = false,
        };
        body.Controls.Add(_log);
        return card;
    }

    private Control BuildFooter()
    {
        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            BackColor = Theme.Surface,
            Padding = new Padding(16, 12, 16, 12),
        };

        var panic = Theme.MakeButton("紧急恢复游戏", primary: true);
        panic.Width = 140;
        panic.Dock = DockStyle.Left;
        panic.Click += (_, _) => Rescue("已手动强制恢复游戏。");

        var hint = Theme.MakeLabel("", 8.5f, FontStyle.Regular, Theme.TextMuted);
        hint.Dock = DockStyle.Right;
        hint.Text = "设置自动保存";

        footer.Controls.Add(hint);
        footer.Controls.Add(panic);
        return footer;
    }

    private static NumericUpDown MakeNumeric(decimal min, decimal max, decimal step, decimal value, int decimals = 1)
        => new()
        {
            Minimum = min,
            Maximum = max,
            Increment = step,
            DecimalPlaces = decimals,
            Value = Math.Clamp(value, min, max),
            Width = 70,
            BackColor = Theme.SurfaceAlt,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = Theme.UiFont(9f),
        };

    /// <summary>
    /// Shows which side of the threshold the current setting is on.
    ///
    /// The effect is binary — either the frame time crosses the engine's delta clamp or it does
    /// not — so a bare percentage tells the user nothing about whether their setting will work.
    /// The bands come from measurements on the real game: 5% and 8% dodge, 10% does not.
    /// </summary>
    /// <summary>
    /// Shows which side of the threshold the current setting is on.
    ///
    /// The effect is binary — either a frame's wall-clock time crosses the engine's delta clamp or
    /// it does not — so a bare percentage tells the user nothing about whether their setting will
    /// work. Worse, settings above the threshold still drop the frame rate, so they look like they
    /// are doing something while delivering nothing. The bands come from measurements on the real
    /// game: 5% dodges, 8% is marginal, 10% does not.
    /// </summary>
    private void UpdateSpeedLabel()
    {
        double percent = _speedSlider.Value / 2.0;
        if (percent <= 6.0)
        {
            _speedLabel.Text = $"{percent:0.#}%　有效区";
            _speedLabel.ForeColor = Theme.Good;
        }
        else if (percent <= 8.0)
        {
            _speedLabel.Text = $"{percent:0.#}%　临界，时灵时不灵";
            _speedLabel.ForeColor = Theme.Warn;
        }
        else
        {
            _speedLabel.Text = $"{percent:0.#}%　无效，只掉帧";
            _speedLabel.ForeColor = Theme.Danger;
        }
        UpdateWindowLabel();
    }

    /// <summary>
    /// Shows the absolute length of each run window, which is the quantity that actually decides
    /// whether the throttle behaves as labelled.
    ///
    /// Measured against a loaded machine: a window under about 2 ms frequently delivers no CPU at
    /// all, because the resumed process cannot be dispatched onto a core before the window closes.
    /// The requested percentage is then a fiction — the effect degrades toward a continuous freeze.
    /// The user cannot infer this from "5%" and "16 ms" on their own, so it is spelled out.
    /// </summary>
    private void UpdateWindowLabel()
    {
        if (_windowLabel == null) return;
        double fraction = _speedSlider.Value / 200.0;
        double windowMs = (double)_periodMs.Value * fraction;

        _windowLabel.Text = $"运行窗口 {windowMs:0.00} 毫秒";
        if (windowMs >= 2.0)
        {
            _windowLabel.ForeColor = Theme.TextMuted;
        }
        else
        {
            _windowLabel.Text += "（偏短，实际减速会强于设定值，接近连续冻结）";
            _windowLabel.ForeColor = Theme.Warn;
        }
    }

    // ------------------------------------------------------------------ game attach / detach

    private void PollGame()
    {
        // Never tear down the engine while it is holding a suspension. Detach disposes the engine
        // and the suspender, and doing that mid-effect would race the worker's own release.
        if (_engine is { ActiveKind: not EffectKind.None }) return;

        var info = GameLocator.Find(_config.ProcessNames);

        if (info == null)
        {
            if (_attachedPid != 0) Detach("游戏已退出");
            _statusPill.Text = "未检测到游戏";
            _statusPill.ForeColor = Theme.TextMuted;
            _gameLine.Text = $"正在等待进程：{string.Join(", ", _config.ProcessNames.Select(n => n + ".exe"))}";
            _protectionLine.Text = "启动游戏后会自动连接。";
            return;
        }

        if (_attachedPid == info.Pid && _suspender is { IsAlive: true }) return;

        if (_attachedPid != 0) Detach("游戏进程已变化");

        if (!GameLocator.CanControl(info.Pid, out string reason))
        {
            _statusPill.Text = "无法控制游戏";
            _statusPill.ForeColor = Theme.Danger;
            _gameLine.Text = info.ToString();
            _protectionLine.Text = reason;
            return;
        }

        Attach(info);
    }

    private void Attach(GameProcessInfo info)
    {
        try
        {
            using var process = Process.GetProcessById(info.Pid);
            _suspender = ProcessSuspender.Open(process);
        }
        catch (SuspenderException ex)
        {
            _statusPill.Text = "无法控制游戏";
            _statusPill.ForeColor = Theme.Danger;
            _gameLine.Text = info.ToString();
            _protectionLine.Text = ex.Message.Replace("\n", " ");
            AppendLog(ex.Message.Replace("\n", " "));
            return;
        }
        catch (Exception ex)
        {
            AppendLog($"连接游戏失败：{ex.Message}");
            return;
        }

        // The kernel dead-man switch only exists on Windows 11. Without it, the out-of-process
        // guardian is the ONLY thing that can rescue the game if this app dies mid-suspend — so a
        // failed launch is not a detail to swallow. If neither exists we refuse to arm the effects
        // rather than offering a freeze with no way back.
        string guardianError = string.Empty;
        if (!_suspender.HasKernelDeadMan)
        {
            _guardian = Guardian.Launch(info.Pid, _suspender.StartTimeUtcTicks, Environment.ProcessId, out guardianError);
            if (_guardian == null)
            {
                _statusPill.Text = "已禁用";
                _statusPill.ForeColor = Theme.Danger;
                _gameLine.Text = info.ToString();
                _protectionLine.Text = $"保护：无。本系统不支持内核安全绳，且守护进程启动失败（{guardianError}）。为避免游戏被永久冻结，功能已禁用。";
                _protectionLine.ForeColor = Theme.Danger;
                AppendLog($"守护进程启动失败，已禁用功能：{guardianError}");

                _suspender.Dispose();
                _suspender = null;
                return;
            }
        }

        _engine = new EffectEngine(_suspender, _config);
        _engine.Log += message => PostToUi(() => AppendLog(message));
        _engine.Changed += kind => PostToUi(() => OnEffectChanged(kind));

        _router = new HotkeyRouter(_config, _engine);
        _router.Log += message => PostToUi(() => AppendLog(message));

        _attachedPid = info.Pid;

        _statusPill.Text = "已就绪";
        _statusPill.ForeColor = Theme.Good;
        _gameLine.Text = info.ToString();
        _protectionLine.Text = _suspender.HasKernelDeadMan
            ? "保护：内核安全绳已启用（本程序崩溃时系统会自动恢复游戏）。"
            : "保护：守护进程已启动（本系统不支持内核安全绳，已降级）。";
        _protectionLine.ForeColor = _suspender.HasKernelDeadMan ? Theme.Good : Theme.Warn;

        AppendLog($"已连接：{info}");

        if (GameLocator.IsExclusiveFullscreenActive())
            AppendLog("警告：检测到独占全屏。建议在游戏里改为窗口或无边框模式。");
    }

    /// <summary>
    /// Marshals to the UI thread only when there is still a window to marshal to.
    ///
    /// Control.BeginInvoke throws if the handle does not exist yet or has been destroyed, and these
    /// callbacks arrive from the engine's worker and watchdog threads — an unhandled exception
    /// there would take the process down, potentially while the game is suspended.
    /// </summary>
    private void PostToUi(Action action)
    {
        try
        {
            if (!IsHandleCreated || IsDisposed || Disposing) return;
            BeginInvoke(action);
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private void Detach(string reason)
    {
        AppendLog($"断开连接：{reason}");
        try { _engine?.Dispose(); } catch { }
        try { _suspender?.Dispose(); } catch { }
        try
        {
            if (_guardian is { HasExited: false }) _guardian.Kill();
        }
        catch { }

        _engine = null;
        _suspender = null;
        _router = null;
        _guardian = null;
        _attachedPid = 0;
    }

    private void OnEffectChanged(EffectKind kind)
    {
        if (_hook != null) _hook.DeferReinstall = kind != EffectKind.None;

        switch (kind)
        {
            case EffectKind.Freeze:
                _statusPill.Text = "冻结中";
                _statusPill.ForeColor = Theme.Accent;
                break;
            case EffectKind.SlowMotion:
                _statusPill.Text = "慢放中";
                _statusPill.ForeColor = Theme.Accent;
                break;
            default:
                _statusPill.Text = _attachedPid != 0 ? "已就绪" : "未检测到游戏";
                _statusPill.ForeColor = _attachedPid != 0 ? Theme.Good : Theme.TextMuted;
                break;
        }
    }

    // ------------------------------------------------------------------ hotkeys

    private void OnHookKey(KeyEvent evt)
    {
        if (_captureTarget != null)
        {
            if (!evt.IsDown) return;
            // Sample the modifiers here, on the key event itself. CompleteCapture runs later on the
            // UI thread, by which time the user may already have let go of Ctrl or Shift — reading
            // them there records the wrong binding.
            bool ctrl = (NativeMethods.GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool shift = (NativeMethods.GetAsyncKeyState(0x10) & 0x8000) != 0;
            bool alt = (NativeMethods.GetAsyncKeyState(0x12) & 0x8000) != 0;
            PostToUi(() => CompleteCapture(evt.VirtualKey, ctrl, shift, alt));
            return;
        }
        _router?.OnKey(evt);
    }

    private void BeginCapture(HotkeyBinding target, Button button)
    {
        if (_captureTarget != null) return;
        _captureTarget = target;
        _captureButton = button;
        _captureOriginalText = button.Text;
        button.Text = "请按下按键或鼠标侧键…";
        button.ForeColor = Theme.Warn;
        if (_router != null) _router.CaptureMode = true;
    }

    private void CompleteCapture(int vk, bool ctrl, bool shift, bool alt)
    {
        var target = _captureTarget;
        var button = _captureButton;
        _captureTarget = null;
        _captureButton = null;
        if (_router != null) _router.CaptureMode = false;
        if (target == null || button == null) return;

        // Escape cancels rather than binding — it is the universal panic key and binding it here
        // would take that away.
        if (vk == 0x1B)
        {
            button.Text = _captureOriginalText;
            button.ForeColor = Theme.Text;
            return;
        }

        // A bare modifier makes a useless binding: it would fire the moment the user reaches for
        // any combination that includes it.
        if (vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5)
        {
            button.Text = _captureOriginalText;
            button.ForeColor = Theme.Text;
            AppendLog("不能只绑定修饰键，请按一个普通按键。");
            return;
        }

        target.VirtualKey = vk;
        target.Ctrl = ctrl;
        target.Shift = shift;
        target.Alt = alt;

        button.Text = target.ToString();
        button.ForeColor = Theme.Text;
        SaveNow();
        AppendLog($"快捷键已更新：{target}");

        RegisterPanicHotkey();
    }

    /// <summary>
    /// A second, independent route to the panic action. RegisterHotKey is handled by the window
    /// manager, so it still works if the low-level hook has been evicted.
    /// </summary>
    private void RegisterPanicHotkey()
    {
        if (!IsHandleCreated) return;
        NativeMethods.UnregisterHotKey(Handle, PanicHotkeyId);
        if (!_config.PanicKey.IsBound) return;

        // RegisterHotKey only accepts keyboard keys. A mouse binding still works through the
        // low-level hook — it just does not get this second, independent route, so say so plainly
        // rather than reporting a registration failure that is not one.
        if (LowLevelInputHook.IsMouseButton(_config.PanicKey.VirtualKey))
        {
            AppendLog("紧急恢复键绑定为鼠标按键：仅通过鼠标钩子生效，少了一层冗余。" +
                      "建议紧急恢复键用键盘组合，把鼠标侧键留给冻结/慢放。");
            return;
        }

        uint modifiers = NativeMethods.MOD_NOREPEAT;
        if (_config.PanicKey.Ctrl) modifiers |= NativeMethods.MOD_CONTROL;
        if (_config.PanicKey.Shift) modifiers |= NativeMethods.MOD_SHIFT;
        if (_config.PanicKey.Alt) modifiers |= NativeMethods.MOD_ALT;

        // Registration fails if another application already owns the combination. This is the
        // redundant route to the rescue, so the user needs to know it is missing rather than
        // discovering it at the moment they need it.
        if (!NativeMethods.RegisterHotKey(Handle, PanicHotkeyId, modifiers, (uint)_config.PanicKey.VirtualKey))
        {
            AppendLog($"全局紧急恢复热键注册失败（{_config.PanicKey} 可能已被其他程序占用）。" +
                      "键盘钩子仍会响应该组合，但少了一层冗余，建议换一个组合。");
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterPanicHotkey();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY && m.WParam.ToInt32() == PanicHotkeyId)
        {
            Rescue("紧急恢复（全局热键）。");
            return;
        }
        base.WndProc(ref m);
    }

    // ------------------------------------------------------------------ misc

    /// <summary>Returns false when the user declined, in which case the form is closing.</summary>
    private bool ShowRiskDialog()
    {
        using var dialog = new RiskDialog();
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _config.RiskAcknowledged = true;
            SaveNow();
            return true;
        }
        Close();
        return false;
    }

    /// <summary>
    /// The single manual rescue path. Resumes first and reports second: logging touches an
    /// arbitrary control, and a failure there must not be able to skip the resume.
    /// </summary>
    private void Rescue(string message)
    {
        try { _engine?.PanicResume(); } catch { }
        try { _suspender?.ForceResume(); } catch { }
        AppendLog(message);
    }

    private void AppendLog(string message)
    {
        if (_log.Items.Count > 300) _log.Items.RemoveAt(0);
        _log.Items.Add($"{DateTime.Now:HH:mm:ss}  {message}");
        _log.TopIndex = _log.Items.Count - 1;
    }

    /// <summary>
    /// Defers the write. Sliders raise ValueChanged per pixel of travel, and each direct save is a
    /// whole-file rewrite; debouncing turns a drag into one write instead of ninety.
    /// </summary>
    private void Save()
    {
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    /// <summary>Writes immediately. For changes that must not be lost to a crash, e.g. consent.</summary>
    private void SaveNow()
    {
        _saveDebounce.Stop();
        _config.Normalize();
        _config.Save();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _gamePoller.Stop();

        // Release the game before anything that can block or throw. The Disposes below join
        // threads with timeouts and touch native handles; if one of them misbehaves, the game must
        // already be running.
        try { _engine?.PanicResume(); } catch { }
        try { _suspender?.ForceResume(); } catch { }

        try { _hook.Dispose(); } catch { }
        try { _engine?.Dispose(); } catch { }
        try { _suspender?.Dispose(); } catch { }

        try
        {
            if (IsHandleCreated) NativeMethods.UnregisterHotKey(Handle, PanicHotkeyId);
        }
        catch { }

        // Kill the guardian last: until this point it is still our backstop. Once the suspender is
        // disposed the game is provably running, so the guardian has nothing left to protect.
        try
        {
            if (_guardian is { HasExited: false }) _guardian.Kill();
        }
        catch { }

        try { _saveDebounce.Stop(); } catch { }
        SaveNow();

        base.OnFormClosing(e);
    }
}
