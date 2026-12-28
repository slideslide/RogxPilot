using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

internal static class Eclipse
{
    internal static readonly Color Surface = Color.FromArgb(28, 29, 33);
    internal static readonly Color Hover = Color.FromArgb(45, 46, 52);
    internal static readonly Color Line = Color.FromArgb(38, 39, 44);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string app, string? id);

    internal static void DarkCaption(IntPtr handle)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || SystemInformation.HighContrast) return;
        int enabled = 1;
        int attribute = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985) ? 20 : 19;
        DwmSetWindowAttribute(handle, attribute, ref enabled, sizeof(int));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int black = 0;
            DwmSetWindowAttribute(handle, 35, ref black, sizeof(int));
        }
    }

    internal static void DarkScroll(Control control)
    {
        control.HandleCreated += (_, _) =>
        {
            if (!SystemInformation.HighContrast) SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
        };
    }

    internal static void ButtonStyle(ButtonBase button)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Hover;
        button.FlatAppearance.MouseDownBackColor = Line;
        button.BackColor = Surface;
        button.ForeColor = Style.Fg;
        button.UseVisualStyleBackColor = false;
    }

    internal static void Select(ButtonBase button, bool active)
    {
        if (button.BackColor == (active ? Style.Fg : Surface)) return;
        button.BackColor = active ? Style.Fg : Surface;
        button.ForeColor = active ? Color.Black : Style.Fg;
        button.FlatAppearance.MouseOverBackColor = active ? Color.White : Hover;
        button.FlatAppearance.MouseDownBackColor = active ? Color.Gainsboro : Line;
    }

    internal static ContextMenuStrip Menu() => new()
    {
        BackColor = Style.Card, ForeColor = Style.Fg, Renderer = new MenuRenderer(),
        Padding = new Padding(4, 6, 4, 6)
    };

    private sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Style.Fg : Style.Dim;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Style.Fg;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            using var brush = new SolidBrush(Style.Fg);
            var rect = e.ImageRectangle;
            e.Graphics.FillEllipse(brush, rect.Left + rect.Width / 3, rect.Top + rect.Height / 3, rect.Width / 3, rect.Height / 3);
        }
    }

    private sealed class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Style.Card;
        public override Color ImageMarginGradientBegin => Style.Card;
        public override Color ImageMarginGradientMiddle => Style.Card;
        public override Color ImageMarginGradientEnd => Style.Card;
        public override Color MenuBorder => Line;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
    }
}

internal sealed class PilotHeader : Panel
{
    private readonly Bitmap _moon;

    public PilotHeader()
    {
        DoubleBuffered = true;
        BackColor = Color.Black;
        using var stream = typeof(PilotHeader).Assembly.GetManifestResourceStream("RogxPowerDaemon.design.eclipse.png");
        using var full = new Bitmap(stream!);
        // Reuse just the artwork at the approved intensity, excluding the mock controls.
        _moon = full.Clone(new Rectangle(340, 65, 390, 298), full.PixelFormat);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        int width = Height * 5 / 4;
        e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        e.Graphics.DrawImage(_moon, new Rectangle((Width - width) / 2, Height / 40, width, width * _moon.Height / _moon.Width));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _moon.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class NavButton : Button
{
    private bool _active;
    private readonly OrbitGlyph _glyph;
    private readonly ToolTip _tip = new();

    public NavButton(string title) : this(title, title switch
    {
        "快捷控制" or "运行控制" => OrbitGlyph.Sliders,
        "概览" => OrbitGlyph.Home,
        "场景配置" => OrbitGlyph.Grid,
        "应用策略" => OrbitGlyph.Apps,
        "历史与诊断" => OrbitGlyph.History,
        _ => OrbitGlyph.Info
    }) { }

    public NavButton(string title, OrbitGlyph glyph)
    {
        Text = "";
        AccessibleName = title;
        AccessibleDescription = "页面导航";
        _glyph = glyph;
        _tip.SetToolTip(this, title);
        Size = new Size(52, 52);
        Margin = new Padding(3, 1, 3, 1);
        Eclipse.ButtonStyle(this);
        BackColor = Style.Bg;
        FlatAppearance.MouseOverBackColor = Style.Bg;
        ForeColor = Style.Dim;
        AccessibleRole = AccessibleRole.PageTab;
    }

    internal void SetActive(bool selected)
    {
        _active = selected;
        ForeColor = selected ? Style.Fg : Style.Dim;
        AccessibleDescription = selected ? "当前页面" : null;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Style.Bg);
        var bounds = new RectangleF(5, 5, Width - 10, Height - 10);
        if (_active || ClientRectangle.Contains(PointToClient(MousePosition)))
        {
            using var halo = new SolidBrush(Color.FromArgb(_active ? 25 : 13, Style.Fg));
            e.Graphics.FillEllipse(halo, bounds);
        }
        OrbitArt.Draw(e.Graphics, _glyph, RectangleF.Inflate(bounds, -10, -10), _active || Focused ? Style.Fg : Style.Dim);
        if (_active) OrbitArt.Dot(e.Graphics, new PointF(Width / 2f, Height - 4f), Math.Max(1.5f, LogicalToDeviceUnits(1)), Style.Fg);
        if (Focused && ShowFocusCues) OrbitArt.FocusArc(e.Graphics, bounds, Style.Fg);
    }
}


internal class ActionButton : Button
{
    private bool _hovered;
    private bool _pressed;

    public ActionButton()
    {
        Eclipse.ButtonStyle(this);
        DoubleBuffered = true;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _pressed = true; Invalidate(); }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); _pressed = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Style.Card);
        var color = _pressed && _hovered ? FlatAppearance.MouseDownBackColor
            : _hovered ? FlatAppearance.MouseOverBackColor : BackColor;
        int diameter = Math.Min(Math.Min(Height, Width), LogicalToDeviceUnits(14));
        if (diameter < 1) return;
        using var shape = new System.Drawing.Drawing2D.GraphicsPath();
        shape.AddArc(0, 0, diameter, diameter, 180, 90);
        shape.AddArc(Width - diameter, 0, diameter, diameter, 270, 90);
        shape.AddArc(Width - diameter, Height - diameter, diameter, diameter, 0, 90);
        shape.AddArc(0, Height - diameter, diameter, diameter, 90, 90);
        shape.CloseFigure();
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(color);
        g.FillPath(brush, shape);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? ForeColor : Style.Dim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        if (Focused && ShowFocusCues) OrbitArt.FocusArc(g, ClientRectangle, ForeColor);
    }
}

// Retain numeric validation, arrow keys and the native editor while using dark step buttons.
internal sealed class NumberField : Panel
{
    private readonly NumericUpDown _editor;
    internal decimal Value { get => _editor.Value; set => _editor.Value = value; }

    internal NumberField(int min, int max, int step, int value)
    {
        BackColor = Eclipse.Surface;
        Size = new Size(152, 44);
        _editor = new NumericUpDown
        {
            Minimum = min, Maximum = max, Increment = step, Value = value,
            BorderStyle = BorderStyle.None, BackColor = BackColor, ForeColor = Style.Fg,
            TextAlign = HorizontalAlignment.Center
        };
        var down = new ActionButton { Dock = DockStyle.Left, Width = 44, Text = "−", AccessibleName = "减少" };
        var up = new ActionButton { Dock = DockStyle.Right, Width = 44, Text = "+", AccessibleName = "增加" };
        var field = new Panel { Dock = DockStyle.Fill };
        field.Controls.Add(_editor);
        field.Layout += (_, _) =>
        {
            int arrows = _editor.Controls.Cast<Control>().First(c => c is not TextBox).Width;
            _editor.Width = field.ClientSize.Width + arrows;
            _editor.Top = (field.ClientSize.Height - _editor.Height) / 2;
        };
        down.Click += (_, _) => _editor.DownButton();
        up.Click += (_, _) => _editor.UpButton();
        Controls.AddRange(new Control[] { field, down, up });
    }
}
