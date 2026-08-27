using System.Drawing.Drawing2D;

namespace SkyGuard.UI;

/// <summary>
/// An owner-drawn check box.
///
/// The stock control draws its box with the system theme, which on a dark background renders as a
/// dark square on a dark square — the tick is effectively invisible and the user cannot tell a
/// checked option from an unchecked one. Painting it ourselves is the only reliable fix.
/// </summary>
internal sealed class DarkCheckBox : CheckBox
{
    private const int BoxSize = 15;
    private const int TextGap = 8;

    public DarkCheckBox()
    {
        SetStyle(ControlStyles.UserPaint
               | ControlStyles.AllPaintingInWmPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.SupportsTransparentBackColor, true);
        FlatStyle = FlatStyle.Flat;
        Cursor = Cursors.Hand;
    }

    /// <summary>
    /// The immediate parent is usually a transparent layout panel, and clearing to
    /// Color.Transparent paints an actual grey rather than showing the card through it. Walk up
    /// until a real colour is found.
    /// </summary>
    private Color ResolveBackground()
    {
        for (Control? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
        {
            if (ancestor.BackColor.A == 255 && ancestor.BackColor != Color.Transparent)
                return ancestor.BackColor;
        }
        return Theme.Surface;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        Size textSize = TextRenderer.MeasureText(Text, Font);
        return new Size(BoxSize + TextGap + textSize.Width + 2, Math.Max(BoxSize, textSize.Height) + 4);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        g.Clear(ResolveBackground());

        int top = (Height - BoxSize) / 2;
        var box = new Rectangle(0, top, BoxSize, BoxSize);

        if (Checked)
        {
            using var fill = new SolidBrush(Theme.Accent);
            g.FillRectangle(fill, box);

            using var tick = new Pen(Color.FromArgb(16, 18, 24), 2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.DrawLines(tick, new[]
            {
                new PointF(box.Left + 3.5f, box.Top + 7.5f),
                new PointF(box.Left + 6.2f, box.Top + 10.5f),
                new PointF(box.Left + 11.5f, box.Top + 4.5f),
            });
        }
        else
        {
            using var fill = new SolidBrush(Theme.SurfaceAlt);
            g.FillRectangle(fill, box);
            using var border = new Pen(Theme.Border);
            g.DrawRectangle(border, box);
        }

        TextRenderer.DrawText(
            g, Text, Font,
            new Rectangle(BoxSize + TextGap, 0, Width - BoxSize - TextGap, Height),
            Enabled ? ForeColor : Theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        if (Focused)
        {
            using var focus = new Pen(Theme.Accent) { DashStyle = DashStyle.Dot };
            g.DrawRectangle(focus, new Rectangle(box.Left - 2, box.Top - 2, BoxSize + 3, BoxSize + 3));
        }
    }
}
