using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

internal static class Eclipse
{
    internal static readonly Color Surface = Color.FromArgb(18, 20, 24);
    internal static readonly Color Hover = Color.FromArgb(32, 36, 42);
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

    internal static ContextMenuStrip Menu()
    {
        var menu = new ContextMenuStrip { BackColor = Style.Card, ForeColor = Style.Fg, Renderer = new MenuRenderer() };
        menu.Opening += (_, _) => LayoutMenu(menu);
        return menu;
    }

    internal static void LayoutMenu(ToolStripDropDown menu)
    {
        int U(int dip) => UiScale.Units(menu, dip);
        menu.SuspendLayout();
        try
        {
            menu.Padding = new Padding(0, U(6), 0, U(6));
            menu.ImageScalingSize = new Size(U(19), U(19));
            foreach (ToolStripMenuItem entry in menu.Items.OfType<ToolStripMenuItem>())
            {
                entry.Padding = Padding.Empty;
                if (entry is ThemeChoice)
                {
                    entry.AutoSize = false;
                    int width = Math.Max(U(174), U(122) + TextRenderer.MeasureText(entry.Text, entry.Font).Width);
                    entry.Size = new Size(width, Math.Max(U(72), entry.Font.Height + U(12)));
                    menu.MinimumSize = new Size(width + 1, 0);
                    continue;
                }
                int height = entry.GetPreferredSize(Size.Empty).Height;
                int vertical = Math.Max(0, U(44) - height);
                entry.Padding = new Padding(0, vertical / 2, 0, vertical - vertical / 2);
                if (!entry.HasDropDownItems) continue;
                var child = entry.DropDown;
                child.BackColor = Style.Card;
                child.ForeColor = Style.Fg;
                child.Renderer = menu.Renderer;
                LayoutMenu(child);
            }
        }
        finally { menu.ResumeLayout(); }
    }
    private sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var bounds = new Rectangle(e.TextRectangle.Left, 0, e.TextRectangle.Width, e.Item.Height);
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, bounds, e.Item.Enabled ? Style.Fg : Style.Dim,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Style.Fg;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
        {
            if (e.Item is not ToolStripMenuItem { Checked: true }) base.OnRenderItemImage(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            using var brush = new SolidBrush(Style.Fg);
            var rect = e.ImageRectangle;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.FillEllipse(brush, rect.Left + rect.Width / 3f, rect.Top + rect.Height / 3f, rect.Width / 3f, rect.Height / 3f);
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

internal sealed class NavButton : OrbitButton
{
    public NavButton(string title, OrbitGlyph glyph) : base(glyph, title)
    {
        AccessibleRole = AccessibleRole.PageTab;
    }
    internal void SetActive(bool selected) => Selected = selected;
}
internal class ActionButton : Button
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Plain { get; set; }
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
        int diameter = Math.Min(Math.Min(Height, Width), UiScale.Units(this, 24));
        if (diameter < 1) return;
        using var shape = new System.Drawing.Drawing2D.GraphicsPath();
        shape.AddArc(0, 0, diameter, diameter, 180, 90);
        shape.AddArc(Width - diameter, 0, diameter, diameter, 270, 90);
        shape.AddArc(Width - diameter, Height - diameter, diameter, diameter, 0, 90);
        shape.AddArc(0, Height - diameter, diameter, diameter, 90, 90);
        shape.CloseFigure();
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(color);
        if (!Plain || _hovered || _pressed) g.FillPath(brush, shape);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? ForeColor : Style.Dim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        if (Focused && ShowFocusCues)
        {
            int width = Math.Min(Width, Height);
            OrbitArt.FocusArc(g, new Rectangle((Width - width) / 2, 0, width, Height), ForeColor);
        }
    }
}

internal sealed class QuietSwitch : CheckBox
{
    internal QuietSwitch()
    {
        DoubleBuffered = true;
        AutoCheck = false;
        Size = new Size(56, 44);
        AutoSize = false;
        AccessibleRole = AccessibleRole.CheckButton;
        Cursor = Cursors.Hand;
        BackColor = Style.Bg;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Style.Card);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float u = Height / 44f, x = Width / 2f, y = Height / 2f;
        var fill = !Enabled ? Eclipse.Line : Checked ? Color.FromArgb(172, 203, 236) : Color.FromArgb(58, 62, 72);
        using var bar = new Pen(fill, 21 * u) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
        g.DrawLine(bar, x - 9 * u, y, x + 9 * u, y);
        OrbitArt.Dot(g, new PointF(x + (Checked ? 9 : -9) * u, y), 7.5f * u, Checked ? Style.Card : Style.Fg);
        if (Focused && ShowFocusCues) OrbitArt.FocusArc(g, ClientRectangle, Style.Fg);
    }
}

// Retain numeric validation, arrow keys and the native editor while using dark step buttons.
internal sealed class NumberField : Panel
{
    private readonly NumericUpDown _editor;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal decimal Value { get => _editor.Value; set => _editor.Value = value; }

    internal NumberField(int min, int max, int step, int value)
    {
        BackColor = Style.Bg;
        Size = new Size(152, 44);
        _editor = new NumericUpDown
        {
            Minimum = min, Maximum = max, Increment = step, Value = value,
            BorderStyle = BorderStyle.None, BackColor = BackColor, ForeColor = Style.Fg,
            TextAlign = HorizontalAlignment.Center
        };
        var down = new ActionButton { Plain = true, Dock = DockStyle.Left, Width = 44, Text = "−", AccessibleName = "减少" };
        var up = new ActionButton { Plain = true, Dock = DockStyle.Right, Width = 44, Text = "+", AccessibleName = "增加" };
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
