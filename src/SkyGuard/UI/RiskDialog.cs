namespace SkyGuard.UI;

/// <summary>
/// Shown once, before the tool can be used. The user is agreeing to a real (if small) risk to their
/// account, so this states it plainly rather than burying it in a README.
/// </summary>
public sealed class RiskDialog : Form
{
    // Paragraphs are single lines: the TextBox word-wraps, and hand-wrapping on top of that
    // produces ragged half-empty lines at any width but the one it was written for.
    private const string Body = """
        请在使用前读完这一页。

        ▍这个工具做什么
        它调用 Windows 的进程调度接口，让游戏进程暂时得不到 CPU。冻结 = 完全挂起；慢放 = 高频交替挂起与恢复，把帧率压低。

        ▍它不做什么
        不读写游戏内存，不注入 DLL，不修改游戏文件，不伪造任何网络封包。游戏的可执行文件一个字节都不会被改动。

        ▍账号风险（请认真读）
        光遇是全程联网的游戏。thatgamecompany 的用户协议禁止使用第三方程序改变游戏体验，因此本工具在条款上确实属于违规，理论上存在封号风险。

        实际情况是：官方的封号执法集中在经济类外挂（刷蜡烛、非法解锁、脚本自动化）。这类不产生任何收益的防撞操作，被封的风险很低——但不是零。请你自己知情后决定是否使用。

        ▍你可能会遇到的现象
        · 冻结超过约 5 秒，Windows 会给游戏画上「无响应」的幽灵窗口。该窗口的关闭按钮是可以点的，点了会在恢复时直接关掉游戏，所以本工具把冻结硬性限制在 3.5 秒以内。
        · 冻结或慢放期间声音可能出现爆音，恢复后自行消失。
        · 冻结时间过长会触发游戏自己的心跳超时，导致掉线或串线。安全时长取决于官方未公开的参数，只能靠经验，别贪。
        · 服务器在你冻结期间仍在运行。这个技巧之所以有效，是因为撞击判定依赖客户端上报；它不是万能的。

        ▍如果游戏卡住不动了
        1. 按紧急恢复键（默认 Ctrl + Shift + Backspace），或点主界面的「紧急恢复游戏」按钮。
        2. 仍然无效时：任务管理器 → 详细信息 → 找到 Sky.exe → 右键 → 继续（Resume）。

        本工具以 MIT 协议开源，不含任何联网或收集行为。
        """;

    public RiskDialog()
    {
        Text = "使用前须知";
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
        Font = Theme.UiFont();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(640, 560);

        var text = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            // A multiline TextBox only breaks on CRLF. The source literal carries bare LFs, so
            // without this the whole notice renders as one unreadable paragraph.
            Text = Body.ReplaceLineEndings("\r\n"),
            Dock = DockStyle.Fill,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.None,
            Font = Theme.UiFont(9.5f),
            TabStop = false,
        };
        text.GotFocus += (_, _) => text.Select(0, 0);

        var body = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 16, 16, 8),
            BackColor = Theme.Background,
        };
        body.Controls.Add(text);

        var accept = Theme.MakeButton("我已阅读并理解，继续", primary: true);
        accept.Width = 190;
        accept.Height = 34;
        accept.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        var quit = Theme.MakeButton("退出");
        quit.Width = 90;
        quit.Height = 34;
        quit.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Theme.Background,
            Padding = new Padding(0, 10, 16, 0),
        };
        buttons.Controls.Add(accept);
        buttons.Controls.Add(quit);

        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 60,
            BackColor = Theme.Background,
        };
        footer.Controls.Add(buttons);

        Controls.Add(body);
        Controls.Add(footer);

        AcceptButton = accept;
        CancelButton = quit;
    }
}
