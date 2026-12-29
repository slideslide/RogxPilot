using System.Text.Json;

namespace RogxPowerDaemon;

internal enum OrbitTheme { Eclipse, Silk, Aurora }

// One preference file for both menus, including when the desktop widget has never been shown.
internal sealed record DesktopStyle(string Layout = "标准", OrbitTheme Theme = OrbitTheme.Eclipse, int Zoom = 100, int? X = null, int? Y = null)
{
    private static string? _file;
    internal static DesktopStyle Current { get; private set; } = new();
    internal static Color Accent => Current.Theme switch
    {
        OrbitTheme.Aurora => Color.FromArgb(137, 239, 211),
        OrbitTheme.Silk => Color.FromArgb(251, 228, 201),
        _ => Color.FromArgb(211, 231, 255)
    };

    internal static void Load(string? file)
    {
        _file = file;
        Current = new();
        if (file == null || !File.Exists(file)) return;
        try
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(file));
            var root = settings.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            Current = root.Deserialize<DesktopStyle>() ?? new();
            if (!root.TryGetProperty("Theme", out _) && root.TryGetProperty("Silk", out var silk) && silk.ValueKind == JsonValueKind.True)
                Current = Current with { Theme = OrbitTheme.Silk };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _file = null;
            PilotState.Notify("无法读取桌面偏好，本次仅临时应用", true);
        }
    }

    internal void Apply()
    {
        if (Current == this) return;
        bool themeChanged = Current.Theme != Theme;
        Current = this;
        if (_file != null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(this));
                File.Move(_file + ".tmp", _file, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { PilotState.Notify("无法保存桌面偏好，本次仅临时应用", true); }
        }
        if (themeChanged) PilotState.RefreshAppearance();
    }

    internal static void SelectTheme(OrbitTheme theme) => (Current with { Theme = theme }).Apply();

    internal static ToolStripMenuItem ThemeMenu(ToolStripMenuItem menu)
    {
        menu.DropDownItems.Add(new ThemeChoice("月蚀", OrbitTheme.Eclipse));
        menu.DropDownItems.Add(new ThemeChoice("光弦", OrbitTheme.Silk));
        menu.DropDownItems.Add(new ThemeChoice("极光", OrbitTheme.Aurora));
        menu.DropDown.Opening += (_, _) =>
        {
            foreach (ThemeChoice choice in menu.DropDownItems) choice.Checked = Current.Theme == choice.Theme;
        };
        return menu;
    }
}

internal sealed class ThemeChoice : ToolStripMenuItem
{
    internal OrbitTheme Theme { get; }
    internal ThemeChoice(string name, OrbitTheme theme) : base(name)
    {
        Theme = theme;
        Click += (_, _) => DesktopStyle.SelectTheme(Theme);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int U(int dip) => UiScale.Units(Owner!, dip);
        var g = e.Graphics;
        using var background = new SolidBrush(Selected ? Eclipse.Surface : Style.Card);
        g.FillRectangle(background, new Rectangle(Point.Empty, Size));
        int side = U(56);
        var icon = new Rectangle(U(10), (Height - side) / 2, side, side);
        if (Theme == OrbitTheme.Aurora) OrbitArt.Aurora(g, icon, 78, 0, false, false);
        else OrbitArt.Disc(g, icon, 78, 12, Theme == OrbitTheme.Silk);
        var text = Rectangle.FromLTRB(U(78), 0, Width - U(36), Height);
        TextRenderer.DrawText(g, Text, Font, text, Checked || Selected ? Style.Fg : Style.Dim,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);
        if (Checked) OrbitArt.Draw(g, OrbitGlyph.Check, new Rectangle(Width - U(30), (Height - U(20)) / 2, U(20), U(20)), DesktopStyle.Accent);
    }
}
