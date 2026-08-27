using System.Drawing.Drawing2D;

namespace SkyGuard.UI;

internal static class Theme
{
    public static readonly Color Background = Color.FromArgb(24, 26, 33);
    public static readonly Color Surface = Color.FromArgb(33, 36, 45);
    public static readonly Color SurfaceAlt = Color.FromArgb(42, 46, 57);
    public static readonly Color Border = Color.FromArgb(58, 63, 77);
    public static readonly Color Text = Color.FromArgb(232, 234, 240);
    public static readonly Color TextMuted = Color.FromArgb(147, 153, 170);
    public static readonly Color Accent = Color.FromArgb(120, 170, 255);
    public static readonly Color Good = Color.FromArgb(94, 204, 141);
    public static readonly Color Warn = Color.FromArgb(240, 180, 80);
    public static readonly Color Danger = Color.FromArgb(238, 108, 108);

    public static Font UiFont(float size = 9f, FontStyle style = FontStyle.Regular)
        => new("Microsoft YaHei UI", size, style, GraphicsUnit.Point);

    /// <summary>Marks a label whose width should be constrained to its card so it wraps.</summary>
    public const string WrapTag = "wrap";

    public static Label MakeLabel(string text, float size = 9f, FontStyle style = FontStyle.Regular, Color? color = null)
        => new()
        {
            Text = text,
            AutoSize = true,
            Font = UiFont(size, style),
            ForeColor = color ?? Text,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 4, 0, 4),
        };

    /// <summary>
    /// A label that wraps to the width of its card.
    ///
    /// An AutoSize label does not wrap unless MaximumSize bounds its width, and if it wraps only
    /// because the container clipped it, the height it reported during layout is already stale —
    /// which silently cuts the last line off the bottom of the card. <see cref="MakeCard"/> keeps
    /// MaximumSize in sync so the wrapped height is known before the card sizes itself.
    /// </summary>
    public static Label MakeWrapLabel(string text, float size = 9f, Color? color = null)
    {
        var label = MakeLabel(text, size, FontStyle.Regular, color);
        label.Tag = WrapTag;
        return label;
    }

    /// <summary>
    /// A button sized to its caption. Hotkey buttons show bindings of unpredictable length
    /// ("F8" through "Ctrl + Shift + Backspace"), so a fixed width either wastes space or clips
    /// the very binding the user needs to read.
    /// </summary>
    public static Button MakeHotkeyButton(string text)
    {
        var button = MakeButton(text);
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new Size(150, 30);
        button.Padding = new Padding(10, 0, 10, 0);
        return button;
    }

    public static Button MakeButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = false,
            Height = 30,
            Font = UiFont(9f),
            FlatStyle = FlatStyle.Flat,
            ForeColor = primary ? Color.FromArgb(16, 18, 24) : Text,
            BackColor = primary ? Accent : SurfaceAlt,
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Border;
        button.FlatAppearance.BorderSize = 1;
        return button;
    }

    public static CheckBox MakeCheck(string text, bool @checked)
        => new DarkCheckBox
        {
            Text = text,
            Checked = @checked,
            AutoSize = true,
            Font = UiFont(9f),
            ForeColor = Text,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 6, 0, 6),
        };

    /// <summary>
    /// A titled card. Returns the panel callers should add children to.
    ///
    /// The card must live in a container that dictates its width — a TableLayoutPanel column at
    /// 100% — so that AutoSize only ever resolves its height. Letting AutoSize decide both
    /// dimensions makes the width depend on a Dock=Top child whose width depends on the card,
    /// and that circular constraint collapses the card to nothing.
    /// </summary>
    public static (Panel Card, FlowLayoutPanel Body) MakeCard(string title, string? subtitle = null)
    {
        var card = new Panel
        {
            BackColor = Surface,
            Padding = new Padding(14, 12, 14, 12),
            Margin = new Padding(0, 0, 0, 12),
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        card.Paint += (s, e) =>
        {
            var panel = (Panel)s!;
            using var pen = new Pen(Border);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
        };

        var body = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
        };

        var heading = MakeLabel(title, 10.5f, FontStyle.Bold);
        heading.Margin = new Padding(0, 0, 0, subtitle == null ? 8 : 2);
        body.Controls.Add(heading);

        if (subtitle != null)
        {
            var sub = MakeWrapLabel(subtitle, 8.5f, TextMuted);
            sub.Margin = new Padding(0, 0, 0, 8);
            body.Controls.Add(sub);
        }

        card.Controls.Add(body);

        card.SizeChanged += (_, _) => ConstrainWrapLabels(card, body);
        body.ControlAdded += (_, _) => ConstrainWrapLabels(card, body);

        return (card, body);
    }

    private static void ConstrainWrapLabels(Panel card, Control body)
    {
        int available = card.ClientSize.Width - card.Padding.Horizontal;
        if (available < 80) return;
        foreach (Control child in body.Controls)
        {
            if (child is Label { Tag: WrapTag } label)
                label.MaximumSize = new Size(available, 0);
        }
    }

    /// <summary>A horizontal row that lays its children out left to right.</summary>
    public static FlowLayoutPanel Row(params Control[] children)
    {
        var row = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 2, 0, 2),
        };
        foreach (var child in children)
        {
            child.Margin = new Padding(0, 3, 10, 3);
            row.Controls.Add(child);
        }
        return row;
    }
}
