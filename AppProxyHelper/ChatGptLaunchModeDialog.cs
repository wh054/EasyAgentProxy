using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AppProxyHelper;

internal enum ChatGptLaunchMode
{
    Cancel,
    Normal,
    Skydive
}

internal sealed class ChatGptLaunchModeDialog : Form
{
    private const int DialogWidth = 524;
    private const int DialogHeight = 344;

    public ChatGptLaunchMode SelectedMode { get; private set; } = ChatGptLaunchMode.Cancel;

    private ChatGptLaunchModeDialog(string proxyUri, bool skydiveProxyActive)
    {
        Text = "ChatGPT 代理启动模式";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        KeyPreview = true;
        ClientSize = new Size(DialogWidth, DialogHeight);
        MinimumSize = Size;
        MaximumSize = Size;
        Icon = LoadDialogIcon();

        BuildUi(proxyUri, skydiveProxyActive);
        DarkTheme.Apply(this);

        Shown += (_, _) =>
        {
            BringToFront();
            TopMost = true;
            TopMost = false;
            Activate();
            SetForegroundWindow(Handle);
        };
    }

    public static ChatGptLaunchMode Prompt(string proxyUri, bool skydiveProxyActive)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ChatGptLaunchMode.Normal;
        }

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return ShowDialogOnCurrentStaThread(proxyUri, skydiveProxyActive);
        }

        var selected = ChatGptLaunchMode.Cancel;
        var thread = new Thread(() =>
        {
            selected = ShowDialogOnCurrentStaThread(proxyUri, skydiveProxyActive);
        })
        {
            IsBackground = false,
            Name = "ChatGptLaunchModeDialog"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return selected;
    }

    private static ChatGptLaunchMode ShowDialogOnCurrentStaThread(string proxyUri, bool skydiveProxyActive)
    {
        try
        {
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
        }
        catch
        {
            // Already initialized on this process.
        }

        Application.EnableVisualStyles();
        using var dialog = new ChatGptLaunchModeDialog(proxyUri, skydiveProxyActive);
        return dialog.ShowDialog() == DialogResult.OK
            ? dialog.SelectedMode
            : ChatGptLaunchMode.Cancel;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.D1:
            case Keys.NumPad1:
                SelectMode(ChatGptLaunchMode.Normal);
                return true;
            case Keys.D2:
            case Keys.NumPad2:
                SelectMode(ChatGptLaunchMode.Skydive);
                return true;
            case Keys.Escape:
                CancelDialog();
                return true;
            default:
                return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    private void BuildUi(string proxyUri, bool skydiveProxyActive)
    {
        var proxy = ProxyEndpoint.Parse(proxyUri);
        var sanitizedProxy = UriFormatter.Sanitize(proxyUri);
        var proxyLine = proxy.IsSocks
            ? $"当前代理: {sanitizedProxy}（支持 TCP + SOCKS5 UDP）"
            : $"当前代理: {sanitizedProxy}（HTTP 代理，Skydive 仅支持 TCP；建议改用 socks5://）";

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(16, 14, 16, 12)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 102));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 108));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);

        var titleLabel = new Label
        {
            Text = "请选择 ChatGPT 代理启动模式（按数字键 1 / 2 可快速选择）",
            Dock = DockStyle.Fill,
            Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        };
        root.Controls.Add(titleLabel, 0, 0);

        var proxyLabel = new Label
        {
            Text = proxyLine,
            Dock = DockStyle.Fill,
            ForeColor = SystemColors.GrayText,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        root.Controls.Add(proxyLabel, 0, 1);

        var normalButton = MakeOptionButton("1. 普通应用");
        normalButton.Click += (_, _) => SelectMode(ChatGptLaunchMode.Normal);
        root.Controls.Add(
            BuildOptionGroup(
                "常规模式",
                normalButton,
                "仅代理 ChatGPT 桌面端与 Codex .env，免管理员权限。"),
            0,
            2);

        var skydiveButtonText = skydiveProxyActive
            ? "2. Skydive 模式（代理运行中）"
            : "2. Skydive 模式";
        var skydiveButton = MakeOptionButton(skydiveButtonText);
        skydiveButton.Click += (_, _) => SelectMode(ChatGptLaunchMode.Skydive);
        var skydiveDescription = skydiveProxyActive
            ? "复用已运行的 Skydive.exe 进程级透明代理并启动 ChatGPT（无需重复 UAC）。"
            : "启动 ChatGPT 并开启 Skydive.exe 进程级透明代理（TCP + SOCKS5 UDP，需 UAC，不改 Hosts）。";
        root.Controls.Add(
            BuildOptionGroup(
                "Skydive 透明代理模式",
                skydiveButton,
                skydiveDescription),
            0,
            3);

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 6, 0, 0)
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));

        var hintLabel = new Label
        {
            Text = "提示：Skydive 模式会在 ChatGPT 与 Skydive 全部退出后自动停止。",
            Dock = DockStyle.Fill,
            ForeColor = SystemColors.GrayText,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        footer.Controls.Add(hintLabel, 0, 0);

        var cancelButton = new Button
        {
            Text = "取消",
            Dock = DockStyle.Fill,
            Margin = new Padding(2),
            MinimumSize = new Size(0, 30)
        };
        cancelButton.Click += (_, _) => CancelDialog();
        footer.Controls.Add(cancelButton, 1, 0);
        root.Controls.Add(footer, 0, 4);

        AcceptButton = normalButton;
        CancelButton = cancelButton;
    }

    private static Control BuildOptionGroup(string groupTitle, Button actionButton, string description)
    {
        var group = new GroupBox
        {
            Text = groupTitle,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 4, 0, 4)
        };

        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(8, 6, 8, 6)
        };
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        panel.Controls.Add(actionButton, 0, 0);

        var descLabel = new Label
        {
            Text = description,
            Dock = DockStyle.Fill,
            ForeColor = DarkTheme.TextSecondary,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        panel.Controls.Add(descLabel, 0, 1);

        group.Controls.Add(panel);
        return group;
    }

    private static Button MakeOptionButton(string text)
    {
        return new Button
        {
            Text = text,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 1, 0, 2),
            MinimumSize = new Size(0, 34),
            TextAlign = ContentAlignment.MiddleCenter
        };
    }

    private void SelectMode(ChatGptLaunchMode mode)
    {
        SelectedMode = mode;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void CancelDialog()
    {
        SelectedMode = ChatGptLaunchMode.Cancel;
        DialogResult = DialogResult.Cancel;
        Close();
    }

    private static Icon LoadDialogIcon()
    {
        try
        {
            var cachedIcon = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EasyProxy",
                "Icons",
                "chatgpt.ico");
            if (File.Exists(cachedIcon))
            {
                return new Icon(cachedIcon);
            }
        }
        catch
        {
        }

        return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
