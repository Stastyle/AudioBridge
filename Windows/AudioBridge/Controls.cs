using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AudioBridge
{
    internal static class Palette
    {
        public static readonly Color Accent      = Color.FromArgb(15, 108, 189);
        public static readonly Color AccentTint  = Color.FromArgb(232, 242, 252);
        public static readonly Color Text        = Color.FromArgb(32, 32, 32);
        public static readonly Color Muted       = Color.FromArgb(96, 96, 96);
        public static readonly Color Border      = Color.FromArgb(205, 205, 205);

        public static readonly Color Idle        = Color.FromArgb(120, 128, 138);
        public static readonly Color Waiting     = Color.FromArgb(214, 143, 0);
        public static readonly Color Connected   = Color.FromArgb(31, 136, 61);
        public static readonly Color Error       = Color.FromArgb(207, 34, 46);

        public const string IconFont = "Segoe MDL2 Assets";
        public const string GlyphHeadphones = "";
        public const string GlyphSpeakers   = "";
        public const string GlyphCheck      = "";

        /// <summary>A round, coloured app/tray icon with a headphones glyph.</summary>
        public static Icon MakeIcon(Color color, int size)
        {
            using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using (var brush = new SolidBrush(color))
                    g.FillEllipse(brush, 0.5f, 0.5f, size - 1f, size - 1f);
                using var font = new Font(IconFont, size * 0.52f, FontStyle.Regular, GraphicsUnit.Pixel);
                using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(GlyphHeadphones, font, Brushes.White, new RectangleF(0, size * 0.04f, size, size), fmt);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    /// <summary>The small coloured status light next to the headline.</summary>
    internal sealed class StatusDot : Control
    {
        private Color _color = Palette.Idle;

        public StatusDot()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
        }

        public Color Color
        {
            get => _color;
            set { if (_color != value) { _color = value; Invalidate(); } }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent?.BackColor ?? SystemColors.Control);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(_color);
            e.Graphics.FillEllipse(brush, 1, 1, Width - 3, Height - 3);
        }
    }

    /// <summary>
    /// A large "pick a direction" button: icon, title and a one-line explanation.
    /// Shows a highlighted state while that direction is the active one.
    /// </summary>
    internal sealed class ModeCard : Button
    {
        private bool _hover;
        private bool _selected;

        public string Glyph    { get; set; } = "";
        public string Title    { get; set; } = "";
        public string Subtitle { get; set; } = "";

        public bool Selected
        {
            get => _selected;
            set { if (_selected != value) { _selected = value; Invalidate(); } }
        }

        public ModeCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true;  Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e)  { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            float s = DeviceDpi / 96f;

            g.Clear(Parent?.BackColor ?? SystemColors.Control);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color back   = _selected ? Palette.AccentTint : _hover && Enabled ? Color.FromArgb(246, 249, 253) : Color.White;
            Color border = _selected ? Palette.Accent : _hover && Enabled ? Color.FromArgb(140, 170, 205) : Palette.Border;
            float bw = (_selected ? 2f : 1f) * s;

            var rect = new RectangleF(bw / 2, bw / 2, Width - bw - 1, Height - bw - 1);
            using (var path = RoundedRect(rect, 8 * s))
            using (var fill = new SolidBrush(back))
            using (var pen = new Pen(border, bw))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            Color fg    = !Enabled ? Color.FromArgb(160, 160, 160) : _selected ? Palette.Accent : Palette.Text;
            Color subFg = !Enabled ? Color.FromArgb(170, 170, 170) : Palette.Muted;
            const TextFormatFlags Base = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

            using var glyphFont = new Font(Palette.IconFont, 17f);
            using var titleFont = new Font("Segoe UI Semibold", 10.5f);
            using var subFont   = new Font("Segoe UI", 9f);

            var glyphRect = new Rectangle((int)(8 * s), 0, (int)(52 * s), Height);
            TextRenderer.DrawText(g, Glyph, glyphFont, glyphRect, fg, back,
                Base | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            int textX = (int)(64 * s);
            int rightPad = (int)(44 * s);
            var titleRect = new Rectangle(textX, (int)(11 * s), Width - textX - rightPad, (int)(22 * s));
            var subRect   = new Rectangle(textX, (int)(34 * s), Width - textX - rightPad, (int)(20 * s));
            TextRenderer.DrawText(g, Title, titleFont, titleRect, fg, back,
                Base | TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, Subtitle, subFont, subRect, subFg, back,
                Base | TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            if (_selected)
            {
                using var checkFont = new Font(Palette.IconFont, 12f);
                var checkRect = new Rectangle(Width - rightPad, 0, rightPad - (int)(8 * s), Height);
                TextRenderer.DrawText(g, Palette.GlyphCheck, checkFont, checkRect, Palette.Accent, back,
                    Base | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -(int)(4 * s), -(int)(4 * s)));
        }

        private static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            float d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
