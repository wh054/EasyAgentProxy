using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AppProxyHelper;

/// <summary>
/// Neo-Frutiger Aero (千禧后生态拟物科技美学 — 磨玻璃半透明演进版) visual theme engine.
/// Retains the DarkTheme class/member names so all existing callers work without functional changes.
/// </summary>
public static class DarkTheme
{
    // Core Neo-Frutiger Aero Surface & Ink Palette
    public static readonly Color BackgroundDark = Color.FromArgb(222, 244, 255);    // #DEF4FF Sky Base
    public static readonly Color PanelDark = Color.FromArgb(240, 250, 255);         // #F0FAFF Frosted Aero Glass
    public static readonly Color TextLight = Color.FromArgb(6, 40, 64);             // #062840 Deep Sea Primary Ink
    public static readonly Color TextSecondary = Color.FromArgb(16, 64, 98);        // #104062 Secondary Ink
    public static readonly Color TextMuted = Color.FromArgb(54, 104, 138);          // #36688A Muted Ink
    public static readonly Color BorderColor = Color.FromArgb(120, 198, 240);       // #78C6F0 Aero Glass Border

    // Semantic Aero Accents
    public static readonly Color AccentBlue = Color.FromArgb(0, 164, 239);          // #00A4EF Sky Azure
    public static readonly Color AccentCyan = Color.FromArgb(0, 229, 255);          // #00E5FF Cyan Splash
    public static readonly Color AccentRed = Color.FromArgb(217, 56, 72);           // #D93848 Coral Ruby
    public static readonly Color AccentGreen = Color.FromArgb(28, 126, 12);         // #1C7E0C Eco Lawn Green (high contrast)
    public static readonly Color AccentLime = Color.FromArgb(127, 186, 0);          // #7FBA00 Lawn Lime Badge
    public static readonly Color TextboxBg = Color.FromArgb(246, 252, 255);         // #F6FCFF Recessed Crystal Input

    // Doridic / Glacial Console Log Surface
    public static readonly Color LogBg = Color.FromArgb(9, 38, 60);                 // #09263C Glacial Deep Sea Crystal
    public static readonly Color LogFg = Color.FromArgb(150, 238, 255);             // #96EEFF Glacial Ice Cyan

    // Sky-Water-Meadow Panoramic Canvas Stops
    private static readonly Color SkyTop = Color.FromArgb(172, 228, 255);           // #ACE4FF
    private static readonly Color SkyHeaderBottom = Color.FromArgb(204, 239, 255);  // #CCEFFF
    private static readonly Color SkyHorizon = Color.FromArgb(216, 244, 255);       // #D8F4FF
    private static readonly Color MeadowBottom = Color.FromArgb(212, 245, 230);     // #D4F5E6

    private static readonly Lazy<TextureBrush> FrostedNoiseBrush = new(CreateFrostedNoiseBrush);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic Backdrop

    public static void Apply(Form form)
    {
        EnableDoubleBuffering(form);
        form.BackColor = BackgroundDark;
        form.ForeColor = TextLight;
        form.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);

        // Subtle window-level translucency so the desktop softly diffuses through the Aero glass
        form.Opacity = 0.955;

        ApplyAeroTitleBar(form.Handle);
        form.HandleCreated += (_, _) => ApplyAeroTitleBar(form.Handle);
        form.Shown += (_, _) => ApplyAeroTitleBar(form.Handle);

        form.Paint += PaintAeroCanvas;
        form.Resize += (_, _) => form.Invalidate(true);

        ApplyToControls(form.Controls);
    }

    public static void StyleContextMenu(ContextMenuStrip menu)
    {
        menu.BackColor = PanelDark;
        menu.ForeColor = TextLight;
        menu.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
        menu.Renderer = new DarkMenuRenderer();
        foreach (ToolStripItem item in menu.Items)
        {
            StyleMenuItem(item);
        }
    }

    private static TextureBrush CreateFrostedNoiseBrush()
    {
        const int size = 64;
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        var rng = new Random(20070130); // Deterministic seed for fine matte glass grain
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var roll = rng.Next(100);
                if (roll < 28)
                {
                    bmp.SetPixel(x, y, Color.FromArgb(14, 255, 255, 255));
                }
                else if (roll < 42)
                {
                    bmp.SetPixel(x, y, Color.FromArgb(9, 0, 148, 225));
                }
                else
                {
                    bmp.SetPixel(x, y, Color.FromArgb(0, 255, 255, 255));
                }
            }
        }

        return new TextureBrush(bmp, WrapMode.Tile);
    }

    private static void ApplyAeroTitleBar(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows() && Environment.OSVersion.Version.Major >= 10)
            {
                int useDark = 0;
                DwmSetWindowAttribute(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

                if (Environment.OSVersion.Version.Build >= 22000)
                {
                    int backdrop = DWMSBT_TRANSIENTWINDOW;
                    DwmSetWindowAttribute(handle, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

                    int captionColor = ColorTranslator.ToWin32(SkyTop);
                    int textColor = ColorTranslator.ToWin32(TextLight);
                    int borderColor = ColorTranslator.ToWin32(BorderColor);

                    DwmSetWindowAttribute(handle, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
                    DwmSetWindowAttribute(handle, DWMWA_TEXT_COLOR, ref textColor, sizeof(int));
                    DwmSetWindowAttribute(handle, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
                }
            }
        }
        catch
        {
            // Fallback for non-supported Windows versions or environments
        }
    }

    private static void EnableDoubleBuffering(Control control)
    {
        if (control is TabControl or TextBox or ComboBox or NumericUpDown)
        {
            return;
        }

        try
        {
            typeof(Control)
                .GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(control, true, null);
        }
        catch
        {
            // Ignore if reflection is restricted
        }
    }

    private static void PaintAeroCanvas(object? sender, PaintEventArgs e)
    {
        if (sender is not Control surface) return;
        PaintContinuousAeroBackdrop(e.Graphics, surface);
    }

    /// <summary>
    /// Paints the continuous window-space Sky-Water-Meadow gradient + glowing Bokeh light orbs +
    /// caustic wave ribbons so that any translucent frosted glass card placed on top visibly refracts them.
    /// </summary>
    private static void PaintContinuousAeroBackdrop(Graphics g, Control surface)
    {
        var localRect = surface.ClientRectangle;
        if (localRect.Width <= 0 || localRect.Height <= 0) return;

        var root = surface.FindForm() ?? surface;
        var rootRect = root.ClientRectangle;
        if (rootRect.Width <= 0 || rootRect.Height <= 0)
        {
            rootRect = localRect;
        }

        var offset = Point.Empty;
        if (!ReferenceEquals(surface, root) && surface.IsHandleCreated && root.IsHandleCreated)
        {
            offset = root.PointToClient(surface.PointToScreen(Point.Empty));
        }

        var state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(-offset.X, -offset.Y);

            var canvasRect = new Rectangle(0, 0, Math.Max(rootRect.Width, localRect.Width + offset.X), Math.Max(rootRect.Height, localRect.Height + offset.Y));

            // 1. Base Sky -> Water Horizon -> Eco Meadow gradient
            using (var skyBrush = new LinearGradientBrush(canvasRect, SkyTop, MeadowBottom, LinearGradientMode.Vertical))
            {
                skyBrush.InterpolationColors = new ColorBlend(4)
                {
                    Colors = new[]
                    {
                        SkyTop,
                        Color.FromArgb(198, 238, 255),
                        SkyHorizon,
                        MeadowBottom
                    },
                    Positions = new[] { 0f, 0.35f, 0.68f, 1f }
                };
                g.FillRectangle(skyBrush, canvasRect);
            }

            // 2. Flowing Frutiger Aero Aurora / Water Ribbon Waves across the mid-section
            using (var wavePath = new GraphicsPath())
            {
                float w = canvasRect.Width;
                float h = canvasRect.Height;
                wavePath.AddBezier(0, h * 0.32f, w * 0.28f, h * 0.16f, w * 0.65f, h * 0.48f, w, h * 0.26f);
                wavePath.AddLine(w, h * 0.62f, w, h * 0.62f);
                wavePath.AddBezier(w, h * 0.62f, w * 0.62f, h * 0.78f, w * 0.32f, h * 0.42f, 0, h * 0.58f);
                wavePath.CloseFigure();

                using var waveBrush = new LinearGradientBrush(
                    canvasRect,
                    Color.FromArgb(68, 0, 215, 255),
                    Color.FromArgb(48, 127, 218, 90),
                    LinearGradientMode.Horizontal);
                g.FillPath(waveBrush, wavePath);
            }

            // 3. Soft Bokeh Light Orbs behind the glass panels (creates visible translucent depth through cards)
            DrawBokehOrb(g, new Rectangle((int)(canvasRect.Width * 0.06f), (int)(canvasRect.Height * 0.04f), 320, 220), Color.FromArgb(120, 255, 255, 255));
            DrawBokehOrb(g, new Rectangle((int)(canvasRect.Width * 0.58f), -40, 420, 260), Color.FromArgb(95, 0, 210, 255));
            DrawBokehOrb(g, new Rectangle((int)(canvasRect.Width * 0.36f), (int)(canvasRect.Height * 0.24f), 340, 240), Color.FromArgb(78, 110, 230, 150));
            DrawBokehOrb(g, new Rectangle((int)(canvasRect.Width * 0.12f), (int)(canvasRect.Height * 0.38f), 280, 200), Color.FromArgb(85, 70, 195, 255));
            DrawBokehOrb(g, new Rectangle((int)(canvasRect.Width * 0.72f), (int)(canvasRect.Height * 0.34f), 300, 220), Color.FromArgb(110, 255, 255, 255));
        }
        finally
        {
            g.Restore(state);
        }
    }

    private static void DrawBokehOrb(Graphics g, Rectangle bounds, Color centerColor)
    {
        if (bounds.Width <= 4 || bounds.Height <= 4) return;
        using var path = new GraphicsPath();
        path.AddEllipse(bounds);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = centerColor,
            SurroundColors = new[] { Color.FromArgb(0, centerColor.R, centerColor.G, centerColor.B) }
        };
        g.FillPath(brush, path);
    }

    private static void ApplyToControls(Control.ControlCollection controls)
    {
        foreach (Control control in controls)
        {
            EnableDoubleBuffering(control);

            if (control.ContextMenuStrip is not null)
            {
                StyleContextMenu(control.ContextMenuStrip);
            }

            if (control is TabControl tabControl)
            {
                ConfigureTabControl(tabControl);
            }
            else if (control is GroupBox groupBox)
            {
                StyleGroupBox(groupBox);
            }
            else if (control is TableLayoutPanel tableLayoutPanel)
            {
                tableLayoutPanel.BackColor = Color.Transparent;
                tableLayoutPanel.ForeColor = TextLight;
                ApplyToControls(tableLayoutPanel.Controls);
            }
            else if (control is FlowLayoutPanel flowLayoutPanel)
            {
                flowLayoutPanel.BackColor = Color.Transparent;
                flowLayoutPanel.ForeColor = TextLight;
                ApplyToControls(flowLayoutPanel.Controls);
            }
            else if (control is Panel panel)
            {
                if (panel.Parent is GroupBox parentGroup && parentGroup.Text == "动态日志")
                {
                    panel.BackColor = LogBg;
                    panel.Paint += PaintLogFrame;
                }
                else
                {
                    panel.BackColor = Color.Transparent;
                }
                panel.ForeColor = TextLight;
                ApplyToControls(panel.Controls);
            }
            else if (control is Button button)
            {
                StyleButton(button);
            }
            else if (control is TextBox textBox)
            {
                if (textBox.Multiline && textBox.ReadOnly)
                {
                    textBox.BackColor = LogBg;
                    textBox.ForeColor = LogFg;
                    textBox.Font = new Font("Consolas", 9.5F, FontStyle.Regular);
                    textBox.BorderStyle = BorderStyle.FixedSingle;
                }
                else
                {
                    textBox.BackColor = TextboxBg;
                    textBox.ForeColor = TextLight;
                    textBox.BorderStyle = BorderStyle.FixedSingle;
                }
            }
            else if (control is ComboBox comboBox)
            {
                comboBox.BackColor = TextboxBg;
                comboBox.ForeColor = TextLight;
                comboBox.FlatStyle = FlatStyle.Flat;
            }
            else if (control is NumericUpDown numericUpDown)
            {
                numericUpDown.BackColor = TextboxBg;
                numericUpDown.ForeColor = TextLight;
                numericUpDown.BorderStyle = BorderStyle.FixedSingle;
            }
            else if (control is CheckBox checkBox)
            {
                StyleCheckBox(checkBox);
            }
            else if (control is Label label)
            {
                if (label.ForeColor == SystemColors.GrayText)
                {
                    label.ForeColor = TextMuted;
                }
                else
                {
                    label.ForeColor = TextSecondary;
                }
                label.BackColor = Color.Transparent;
            }
            else if (control is MenuStrip menuStrip)
            {
                menuStrip.AutoSize = false;
                menuStrip.Height = 30;
                menuStrip.Padding = new Padding(8, 2, 8, 2);
                menuStrip.BackColor = SkyTop;
                menuStrip.ForeColor = TextLight;
                menuStrip.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
                menuStrip.Renderer = new DarkMenuRenderer();
                foreach (ToolStripItem item in menuStrip.Items)
                {
                    item.Padding = new Padding(6, 2, 6, 2);
                    StyleMenuItem(item);
                }
            }
        }
    }

    private static void PaintLogFrame(object? sender, PaintEventArgs e)
    {
        if (sender is not Panel panel) return;
        var rect = panel.ClientRectangle;
        if (rect.Width <= 2 || rect.Height <= 2) return;

        using var borderPen = new Pen(Color.FromArgb(68, 185, 245), 1);
        e.Graphics.DrawRectangle(borderPen, 0, 0, rect.Width - 1, rect.Height - 1);
    }

    private enum AeroButtonTone
    {
        SecondaryPearl,
        PrimarySky,
        PositiveEmerald,
        DangerRuby
    }

    private static AeroButtonTone GetButtonTone(string text)
    {
        if (text.StartsWith("2. Skydive 模式", StringComparison.Ordinal))
        {
            return AeroButtonTone.PositiveEmerald;
        }

        if (text.StartsWith("1. 普通应用", StringComparison.Ordinal))
        {
            return AeroButtonTone.PrimarySky;
        }

        return text switch
        {
            "启动代理" or "启动" or "保存" => AeroButtonTone.PositiveEmerald,
            "停止" or "停止运行" or "卸载右键菜单" => AeroButtonTone.DangerRuby,
            "检查代理" or "检查" or "一键生成代理启动脚本" or "生成脚本" or "安装/更新右键菜单" => AeroButtonTone.PrimarySky,
            _ => AeroButtonTone.SecondaryPearl
        };
    }

    private static void StyleButton(Button button)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.UseVisualStyleBackColor = false;
        button.BackColor = Color.Transparent;
        button.Cursor = Cursors.Hand;

        var tone = GetButtonTone(button.Text.Trim());
        button.ForeColor = tone == AeroButtonTone.SecondaryPearl ? TextLight : Color.White;

        var isHovered = false;
        var isPressed = false;

        button.MouseEnter += (_, _) => { isHovered = true; button.Invalidate(); };
        button.MouseLeave += (_, _) => { isHovered = false; isPressed = false; button.Invalidate(); };
        button.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                isPressed = true;
                button.Invalidate();
            }
        };
        button.MouseUp += (_, _) => { isPressed = false; button.Invalidate(); };
        button.EnabledChanged += (_, _) => button.Invalidate();

        button.Paint += (sender, e) =>
        {
            if (sender is not Button btn) return;
            var rect = btn.ClientRectangle;
            if (rect.Width <= 4 || rect.Height <= 4) return;

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            // Paint the exact parent frosted glass / aero backdrop slice so button corners are seamlessly transparent
            PaintButtonBackdropSlice(e.Graphics, btn);

            var capsule = new Rectangle(1, 1, rect.Width - 3, rect.Height - 3);
            const int radius = 7;

            GetGelPalette(
                tone,
                btn.Enabled,
                isHovered,
                isPressed,
                out var topUpper,
                out var topLower,
                out var bottomUpper,
                out var bottomLower,
                out var borderColor,
                out var textColor,
                out var darkTextShadow);

            using (var bodyPath = GetRoundedRectanglePath(capsule, radius))
            {
                using (var bodyBrush = new LinearGradientBrush(capsule, topUpper, bottomLower, LinearGradientMode.Vertical))
                {
                    bodyBrush.InterpolationColors = new ColorBlend(4)
                    {
                        Colors = new[] { topUpper, topLower, bottomUpper, bottomLower },
                        Positions = new[] { 0f, 0.48f, 0.52f, 1f }
                    };
                    e.Graphics.FillPath(bodyBrush, bodyPath);
                }

                // Frosted grain inside secondary pearl acrylic buttons
                if (tone == AeroButtonTone.SecondaryPearl || !btn.Enabled)
                {
                    e.Graphics.FillPath(FrostedNoiseBrush.Value, bodyPath);
                }

                // Upper 46% curved specular reflection cap
                var glossHeight = Math.Max(4, (int)(capsule.Height * 0.46f));
                var glossRect = new Rectangle(capsule.X + 2, capsule.Y + 1, capsule.Width - 4, glossHeight);
                if (glossRect.Width > 2 && glossRect.Height > 2)
                {
                    using var glossPath = GetRoundedRectanglePath(glossRect, Math.Max(3, radius - 2));
                    using var glossBrush = new LinearGradientBrush(
                        glossRect,
                        Color.FromArgb(btn.Enabled ? 205 : 120, 255, 255, 255),
                        Color.FromArgb(24, 255, 255, 255),
                        LinearGradientMode.Vertical);
                    e.Graphics.FillPath(glossBrush, glossPath);
                }

                // Inner 1px Fresnel white highlight rim
                var innerRect = new Rectangle(capsule.X + 1, capsule.Y + 1, capsule.Width - 2, capsule.Height - 2);
                if (innerRect.Width > 4 && innerRect.Height > 4)
                {
                    using var innerPen = new Pen(Color.FromArgb(btn.Enabled ? 185 : 105, 255, 255, 255), 1);
                    DrawRoundedRectangle(e.Graphics, innerPen, innerRect, Math.Max(3, radius - 1));
                }

                // Outer crisp border
                using (var outerPen = new Pen(borderColor, 1))
                {
                    e.Graphics.DrawPath(outerPen, bodyPath);
                }
            }

            using var font = new Font(
                btn.Font.FontFamily,
                btn.Font.Size,
                tone == AeroButtonTone.SecondaryPearl ? FontStyle.Regular : FontStyle.Bold);

            var textFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
            var textRect = isPressed
                ? new Rectangle(capsule.X, capsule.Y + 1, capsule.Width, capsule.Height)
                : capsule;

            if (darkTextShadow && btn.Enabled)
            {
                var shadowRect = new Rectangle(textRect.X, textRect.Y + 1, textRect.Width, textRect.Height);
                TextRenderer.DrawText(e.Graphics, btn.Text, font, shadowRect, Color.FromArgb(95, 4, 28, 48), textFlags);
            }

            TextRenderer.DrawText(e.Graphics, btn.Text, font, textRect, textColor, textFlags);
        };
    }

    private static void PaintButtonBackdropSlice(Graphics g, Button btn)
    {
        PaintContinuousAeroBackdrop(g, btn);

        var parentGroup = FindAncestorGroupBox(btn);
        if (parentGroup is not null && parentGroup.IsHandleCreated && btn.IsHandleCreated)
        {
            var offset = parentGroup.PointToClient(btn.PointToScreen(Point.Empty));
            var state = g.Save();
            try
            {
                g.TranslateTransform(-offset.X, -offset.Y);
                PaintFrostedGlassCardSurface(g, parentGroup.ClientRectangle, parentGroup.Text, drawHeaderPill: false);
            }
            finally
            {
                g.Restore(state);
            }
        }
    }

    private static GroupBox? FindAncestorGroupBox(Control control)
    {
        var current = control.Parent;
        while (current is not null)
        {
            if (current is GroupBox gb)
            {
                return gb;
            }
            current = current.Parent;
        }
        return null;
    }

    private static void GetGelPalette(
        AeroButtonTone tone,
        bool enabled,
        bool hovered,
        bool pressed,
        out Color topUpper,
        out Color topLower,
        out Color bottomUpper,
        out Color bottomLower,
        out Color borderColor,
        out Color textColor,
        out bool darkTextShadow)
    {
        if (!enabled)
        {
            // Translucent Frosted Ice disabled capsule
            topUpper = Color.FromArgb(185, 248, 253, 255);
            topLower = Color.FromArgb(165, 232, 246, 254);
            bottomUpper = Color.FromArgb(150, 218, 238, 250);
            bottomLower = Color.FromArgb(175, 236, 248, 255);
            borderColor = Color.FromArgb(175, 162, 206, 234);
            textColor = Color.FromArgb(112, 152, 180);
            darkTextShadow = false;
            return;
        }

        switch (tone)
        {
            case AeroButtonTone.PositiveEmerald:
                topUpper = hovered ? Color.FromArgb(238, 118, 240, 150) : Color.FromArgb(228, 86, 226, 128);
                topLower = hovered ? Color.FromArgb(235, 42, 198, 92) : Color.FromArgb(225, 28, 182, 78);
                bottomUpper = pressed ? Color.FromArgb(240, 14, 138, 52) : Color.FromArgb(232, 18, 156, 62);
                bottomLower = hovered ? Color.FromArgb(238, 62, 218, 112) : Color.FromArgb(228, 42, 198, 90);
                borderColor = Color.FromArgb(215, 14, 128, 50);
                textColor = Color.White;
                darkTextShadow = true;
                break;

            case AeroButtonTone.PrimarySky:
                topUpper = hovered ? Color.FromArgb(238, 122, 226, 255) : Color.FromArgb(228, 82, 206, 255);
                topLower = hovered ? Color.FromArgb(235, 24, 178, 248) : Color.FromArgb(225, 0, 164, 239);
                bottomUpper = pressed ? Color.FromArgb(240, 0, 118, 192) : Color.FromArgb(232, 0, 134, 212);
                bottomLower = hovered ? Color.FromArgb(238, 48, 198, 255) : Color.FromArgb(228, 20, 178, 250);
                borderColor = Color.FromArgb(215, 0, 114, 186);
                textColor = Color.White;
                darkTextShadow = true;
                break;

            case AeroButtonTone.DangerRuby:
                topUpper = hovered ? Color.FromArgb(238, 255, 146, 156) : Color.FromArgb(228, 255, 122, 134);
                topLower = hovered ? Color.FromArgb(235, 238, 76, 90) : Color.FromArgb(225, 224, 62, 76);
                bottomUpper = pressed ? Color.FromArgb(240, 172, 30, 42) : Color.FromArgb(232, 192, 40, 54);
                bottomLower = hovered ? Color.FromArgb(238, 246, 98, 110) : Color.FromArgb(228, 234, 78, 92);
                borderColor = Color.FromArgb(215, 164, 32, 44);
                textColor = Color.White;
                darkTextShadow = true;
                break;

            default:
                // Translucent Pearl Frosted Glass Button
                topUpper = Color.FromArgb(215, 255, 255, 255);
                topLower = hovered ? Color.FromArgb(195, 236, 250, 255) : Color.FromArgb(180, 242, 251, 255);
                bottomUpper = pressed ? Color.FromArgb(190, 194, 232, 252) : (hovered ? Color.FromArgb(180, 204, 238, 255) : Color.FromArgb(165, 214, 240, 255));
                bottomLower = hovered ? Color.FromArgb(205, 238, 251, 255) : Color.FromArgb(190, 244, 252, 255);
                borderColor = hovered ? Color.FromArgb(220, 56, 168, 232) : Color.FromArgb(195, 118, 190, 234);
                textColor = TextLight;
                darkTextShadow = false;
                break;
        }
    }

    private static void StyleCheckBox(CheckBox checkBox)
    {
        checkBox.FlatStyle = FlatStyle.Standard;
        checkBox.BackColor = Color.Transparent;
        UpdateCheckBoxColor(checkBox);

        checkBox.TextChanged += (_, _) => UpdateCheckBoxColor(checkBox);
        checkBox.EnabledChanged += (_, _) => UpdateCheckBoxColor(checkBox);
    }

    private static void UpdateCheckBoxColor(CheckBox checkBox)
    {
        if (checkBox.Text.Contains("已检测到", StringComparison.Ordinal))
        {
            checkBox.ForeColor = AccentGreen;
        }
        else if (!checkBox.Enabled || checkBox.Text.Contains("未安装", StringComparison.Ordinal))
        {
            checkBox.ForeColor = Color.FromArgb(118, 152, 176);
        }
        else
        {
            checkBox.ForeColor = TextLight;
        }
    }

    private static void StyleMenuItem(ToolStripItem item)
    {
        item.ForeColor = TextLight;
        if (item is ToolStripDropDownItem dropDownItem)
        {
            dropDownItem.DropDown.BackColor = PanelDark;
            dropDownItem.DropDown.ForeColor = TextLight;
            dropDownItem.DropDown.Renderer = new DarkMenuRenderer();
            foreach (ToolStripItem subItem in dropDownItem.DropDownItems)
            {
                StyleMenuItem(subItem);
            }
        }
    }

    private static void StyleGroupBox(GroupBox groupBox)
    {
        groupBox.BackColor = Color.Transparent;
        groupBox.ForeColor = TextLight;
        ApplyToControls(groupBox.Controls);

        groupBox.Paint += (sender, e) =>
        {
            if (sender is not GroupBox gb) return;
            var rect = gb.ClientRectangle;
            if (rect.Width <= 8 || rect.Height <= 16) return;

            // 1. Paint continuous window-space Sky-Water-Meadow + Bokeh Orbs behind this GroupBox
            PaintContinuousAeroBackdrop(e.Graphics, gb);

            // 2. Paint the translucent Frosted Glass Card over the backdrop
            PaintFrostedGlassCardSurface(e.Graphics, rect, gb.Text, drawHeaderPill: true);
        };
    }

    private static void PaintFrostedGlassCardSurface(Graphics g, Rectangle rect, string? title, bool drawHeaderPill)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var cardRect = new Rectangle(rect.X + 2, rect.Y + 9, rect.Width - 5, rect.Height - 12);
        if (cardRect.Width <= 6 || cardRect.Height <= 6) return;
        const int radius = 10;

        // Soft outer ambient shadow
        var shadowRect = new Rectangle(cardRect.X + 1, cardRect.Y + 2, cardRect.Width, cardRect.Height);
        using (var shadowBrush = new SolidBrush(Color.FromArgb(22, 6, 42, 68)))
        {
            FillRoundedRectangle(g, shadowBrush, shadowRect, radius);
        }

        using (var cardPath = GetRoundedRectanglePath(cardRect, radius))
        {
            // 1. Translucent Frosted Acrylic Base (Alpha 118..156 lets bokeh orbs & aurora waves diffuse through)
            using (var glassBrush = new LinearGradientBrush(
                cardRect,
                Color.FromArgb(158, 255, 255, 255),
                Color.FromArgb(132, 236, 249, 255),
                LinearGradientMode.Vertical))
            {
                glassBrush.InterpolationColors = new ColorBlend(3)
                {
                    Colors = new[]
                    {
                        Color.FromArgb(162, 255, 255, 255),
                        Color.FromArgb(118, 232, 247, 255),
                        Color.FromArgb(142, 242, 252, 255)
                    },
                    Positions = new[] { 0f, 0.55f, 1f }
                };
                g.FillPath(glassBrush, cardPath);
            }

            // 2. 45-degree Diagonal Glass Refraction Streak (signature Frutiger Aero glass sheen)
            using (var sheenBrush = new LinearGradientBrush(
                cardRect,
                Color.FromArgb(0, 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255),
                LinearGradientMode.ForwardDiagonal))
            {
                sheenBrush.InterpolationColors = new ColorBlend(5)
                {
                    Colors = new[]
                    {
                        Color.FromArgb(25, 255, 255, 255),
                        Color.FromArgb(72, 255, 255, 255),
                        Color.FromArgb(12, 255, 255, 255),
                        Color.FromArgb(52, 220, 248, 255),
                        Color.FromArgb(15, 255, 255, 255)
                    },
                    Positions = new[] { 0f, 0.28f, 0.52f, 0.76f, 1f }
                };
                g.FillPath(sheenBrush, cardPath);
            }

            // 3. Matte Frosted Micro-Grain Texture overlay
            g.FillPath(FrostedNoiseBrush.Value, cardPath);
        }

        // 4. Upper 32% Curved Specular Reflection Band
        var specularHeight = Math.Max(12, Math.Min(40, (int)(cardRect.Height * 0.30f)));
        var specularRect = new Rectangle(cardRect.X + 2, cardRect.Y + 1, cardRect.Width - 4, specularHeight);
        if (specularRect.Width > 4 && specularRect.Height > 4)
        {
            using var specBrush = new LinearGradientBrush(
                specularRect,
                Color.FromArgb(175, 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255),
                LinearGradientMode.Vertical);
            FillRoundedRectangle(g, specBrush, specularRect, radius - 1);
        }

        // 5. Inner 1px crisp white Fresnel highlight border
        var innerRect = new Rectangle(cardRect.X + 1, cardRect.Y + 1, cardRect.Width - 2, cardRect.Height - 2);
        using (var fresnelPen = new Pen(Color.FromArgb(225, 255, 255, 255), 1))
        {
            DrawRoundedRectangle(g, fresnelPen, innerRect, radius - 1);
        }

        // 6. Outer Translucent Sky Crystal border
        using (var borderPen = new Pen(Color.FromArgb(195, 112, 192, 238), 1))
        {
            DrawRoundedRectangle(g, borderPen, cardRect, radius);
        }

        // 7. Frosted Glass Header Pill Badge + Glowing Orb
        if (drawHeaderPill && !string.IsNullOrWhiteSpace(title))
        {
            using var font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            var textSize = TextRenderer.MeasureText(g, title, font);
            var pillWidth = textSize.Width + 24;
            var pillHeight = 20;
            var pillRect = new Rectangle(12, 0, pillWidth, pillHeight);

            using (var pillPath = GetRoundedRectanglePath(pillRect, 8))
            {
                using (var pillBrush = new LinearGradientBrush(
                    pillRect,
                    Color.FromArgb(225, 255, 255, 255),
                    Color.FromArgb(185, 216, 243, 255),
                    LinearGradientMode.Vertical))
                {
                    g.FillPath(pillBrush, pillPath);
                }

                g.FillPath(FrostedNoiseBrush.Value, pillPath);

                using (var pillBorderPen = new Pen(Color.FromArgb(200, 116, 194, 238), 1))
                {
                    g.DrawPath(pillBorderPen, pillPath);
                }
            }

            var orbColor = title == "应用代理生成" ? AccentLime : AccentBlue;
            var orbRect = new Rectangle(pillRect.X + 7, pillRect.Y + 6, 8, 8);
            using (var orbBrush = new SolidBrush(orbColor))
            {
                g.FillEllipse(orbBrush, orbRect);
            }
            using (var orbGloss = new SolidBrush(Color.FromArgb(215, 255, 255, 255)))
            {
                g.FillEllipse(orbGloss, orbRect.X + 1, orbRect.Y + 1, 4, 3);
            }

            TextRenderer.DrawText(
                g,
                title,
                font,
                new Rectangle(pillRect.X + 18, pillRect.Y, textSize.Width + 4, pillHeight),
                TextLight,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);
        }
    }

    public static TabControl CreateDarkTabControl()
    {
        return new DarkTabControl();
    }

    private static void ConfigureTabControl(TabControl tabControl)
    {
        tabControl.DrawMode = TabDrawMode.OwnerDrawFixed;
        tabControl.SizeMode = TabSizeMode.Fixed;
        tabControl.ItemSize = new Size(106, 28);
        tabControl.BackColor = BackgroundDark;
        tabControl.ForeColor = TextLight;
        tabControl.Padding = new Point(16, 5);

        foreach (TabPage page in tabControl.TabPages)
        {
            EnableDoubleBuffering(page);
            page.BackColor = BackgroundDark;
            page.ForeColor = TextLight;
            page.Margin = new Padding(0);
            page.Padding = new Padding(0);
            page.Paint += PaintAeroCanvas;
            ApplyToControls(page.Controls);
        }

        tabControl.DrawItem += (sender, e) =>
        {
            if (sender is not TabControl tc) return;
            if (e.Index < 0 || e.Index >= tc.TabPages.Count) return;

            var page = tc.TabPages[e.Index];
            var isSelected = tc.SelectedIndex == e.Index;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            using (var stripBg = new SolidBrush(SkyHeaderBottom))
            {
                e.Graphics.FillRectangle(stripBg, e.Bounds);
            }

            var tabRect = new Rectangle(
                e.Bounds.X + 2,
                e.Bounds.Y + (isSelected ? 1 : 3),
                e.Bounds.Width - 4,
                e.Bounds.Height - (isSelected ? 2 : 4));

            if (isSelected)
            {
                using (var activePath = GetRoundedRectanglePath(tabRect, 6))
                {
                    using (var activeBrush = new LinearGradientBrush(
                        tabRect,
                        Color.FromArgb(235, 255, 255, 255),
                        Color.FromArgb(195, 222, 245, 255),
                        LinearGradientMode.Vertical))
                    {
                        e.Graphics.FillPath(activeBrush, activePath);
                    }
                    e.Graphics.FillPath(FrostedNoiseBrush.Value, activePath);
                }

                // Sky Azure top crown bar on active tab
                var crownRect = new Rectangle(tabRect.X + 8, tabRect.Y + 1, tabRect.Width - 16, 3);
                using (var crownBrush = new LinearGradientBrush(crownRect, AccentBlue, AccentCyan, LinearGradientMode.Horizontal))
                {
                    FillRoundedRectangle(e.Graphics, crownBrush, crownRect, 1);
                }

                using var activeBorder = new Pen(Color.FromArgb(88, 178, 232), 1);
                DrawRoundedRectangle(e.Graphics, activeBorder, tabRect, 6);
            }
            else
            {
                using (var inactivePath = GetRoundedRectanglePath(tabRect, 6))
                {
                    using (var inactiveBrush = new LinearGradientBrush(
                        tabRect,
                        Color.FromArgb(170, 242, 251, 255),
                        Color.FromArgb(140, 206, 236, 252),
                        LinearGradientMode.Vertical))
                    {
                        e.Graphics.FillPath(inactiveBrush, inactivePath);
                    }
                    e.Graphics.FillPath(FrostedNoiseBrush.Value, inactivePath);
                }

                using var inactiveBorder = new Pen(Color.FromArgb(165, 142, 204, 238), 1);
                DrawRoundedRectangle(e.Graphics, inactiveBorder, tabRect, 6);
            }

            using var font = new Font("Microsoft YaHei UI", 9F, isSelected ? FontStyle.Bold : FontStyle.Regular);
            TextRenderer.DrawText(
                e.Graphics,
                page.Text,
                font,
                tabRect,
                isSelected ? TextLight : TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        };

        tabControl.Paint += (sender, e) =>
        {
            if (sender is not TabControl tc) return;
            if (tc.TabPages.Count == 0) return;

            var lastTabRect = tc.GetTabRect(tc.TabPages.Count - 1);
            var emptyRect = new Rectangle(
                lastTabRect.Right - 1,
                0,
                Math.Max(0, tc.Width - lastTabRect.Right + 2),
                lastTabRect.Height + 2);

            if (emptyRect.Width > 0 && emptyRect.Height > 0)
            {
                using var bgBrush = new SolidBrush(SkyHeaderBottom);
                e.Graphics.FillRectangle(bgBrush, emptyRect);
            }

            using var borderPen = new Pen(BorderColor, 1);
            e.Graphics.DrawLine(borderPen, 0, lastTabRect.Bottom, tc.Width, lastTabRect.Bottom);
            using var highlightPen = new Pen(Color.FromArgb(210, 255, 255, 255), 1);
            e.Graphics.DrawLine(highlightPen, 0, lastTabRect.Bottom + 1, tc.Width, lastTabRect.Bottom + 1);
        };
    }

    private class DarkTabControl : TabControl
    {
        private const int TCM_ADJUSTRECT = 0x1328;

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);

            if (m.Msg == TCM_ADJUSTRECT && !DesignMode)
            {
                var rect = Marshal.PtrToStructure<RECT>(m.LParam);
                rect.Left -= 4;
                rect.Top -= 2;
                rect.Right += 4;
                rect.Bottom += 4;
                Marshal.StructureToPtr(rect, m.LParam, false);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }
    }

    public static void FillRoundedRectangle(Graphics g, Brush brush, Rectangle rect, int radius)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        using var path = GetRoundedRectanglePath(rect, radius);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRectangle(Graphics g, Pen pen, Rectangle rect, int radius)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        using var path = GetRoundedRectanglePath(rect, radius);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawPath(pen, path);
    }

    private static GraphicsPath GetRoundedRectanglePath(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        var clampedRadius = Math.Max(1, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));
        var diameter = clampedRadius * 2;
        var size = new Size(diameter, diameter);
        var arc = new Rectangle(rect.Location, size);

        path.AddArc(arc, 180, 90);
        arc.X = rect.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = rect.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = rect.Left;
        path.AddArc(arc, 90, 90);

        path.CloseFigure();
        return path;
    }

    private class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkMenuColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is MenuStrip)
            {
                var rect = new Rectangle(Point.Empty, e.ToolStrip.Size);
                if (rect.Width <= 0 || rect.Height <= 0) return;

                using var bgBrush = new LinearGradientBrush(
                    rect,
                    SkyTop,
                    SkyHeaderBottom,
                    LinearGradientMode.Vertical);
                e.Graphics.FillRectangle(bgBrush, rect);
                e.Graphics.FillRectangle(FrostedNoiseBrush.Value, rect);

                using var bottomBorder = new Pen(Color.FromArgb(148, 208, 240), 1);
                e.Graphics.DrawLine(bottomBorder, 0, rect.Bottom - 1, rect.Width, rect.Bottom - 1);
            }
            else
            {
                base.OnRenderToolStripBackground(e);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected || e.Item.Pressed)
            {
                var rect = new Rectangle(2, 2, Math.Max(1, e.Item.Size.Width - 4), Math.Max(1, e.Item.Size.Height - 4));
                using var brush = new LinearGradientBrush(
                    rect,
                    Color.FromArgb(230, 248, 254, 255),
                    Color.FromArgb(190, 196, 236, 255),
                    LinearGradientMode.Vertical);
                FillRoundedRectangle(e.Graphics, brush, rect, 5);
                using var borderPen = new Pen(Color.FromArgb(88, 182, 236));
                DrawRoundedRectangle(e.Graphics, borderPen, rect, 5);
            }
            else
            {
                base.OnRenderMenuItemBackground(e);
            }
        }
    }

    private class DarkMenuColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => PanelDark;
        public override Color MenuStripGradientBegin => SkyTop;
        public override Color MenuStripGradientEnd => SkyHeaderBottom;
        public override Color MenuBorder => BorderColor;
        public override Color MenuItemSelected => Color.FromArgb(204, 238, 255);
        public override Color MenuItemBorder => Color.FromArgb(96, 186, 238);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(228, 248, 255);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(190, 234, 255);
        public override Color MenuItemPressedGradientBegin => Color.FromArgb(196, 236, 255);
        public override Color MenuItemPressedGradientEnd => Color.FromArgb(168, 224, 252);
        public override Color ImageMarginGradientBegin => Color.FromArgb(235, 248, 255);
        public override Color ImageMarginGradientMiddle => Color.FromArgb(235, 248, 255);
        public override Color ImageMarginGradientEnd => Color.FromArgb(235, 248, 255);
        public override Color SeparatorDark => BorderColor;
        public override Color SeparatorLight => Color.White;
    }
}
