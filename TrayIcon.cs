namespace NovaTune;

// System tray icon (next to the clock) so NovaTune can keep running while hidden.
public sealed class TrayIcon : IDisposable
{
    readonly System.Windows.Forms.NotifyIcon _ni = new() { Text = "NovaTune", Visible = false };
    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public TrayIcon()
    {
        try { _ni.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        _ni.Icon ??= System.Drawing.SystemIcons.Application;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open NovaTune", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());
        _ni.ContextMenuStrip = menu;
        _ni.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public bool Visible { get => _ni.Visible; set => _ni.Visible = value; }
    public void SetText(string s) => _ni.Text = s.Length > 63 ? s[..63] : s;
    public void Tip(string title, string text) => _ni.ShowBalloonTip(2500, title, text, System.Windows.Forms.ToolTipIcon.Info);
    public void Dispose() { _ni.Visible = false; _ni.Dispose(); }
}
