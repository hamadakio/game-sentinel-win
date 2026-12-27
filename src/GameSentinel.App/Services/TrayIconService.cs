using System.Drawing;
using System.Windows.Forms;

namespace GameSentinel.App.Services;

/// <summary>
/// Isolated WinForms NotifyIcon wrapper so WPF files remain free of namespace conflicts.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _markItem;
    private readonly ToolStripMenuItem _stopItem;

    public event EventHandler? RestoreRequested;
    public event EventHandler? MarkRequested;
    public event EventHandler? StopReportRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Restaurar GameSentinel", null, (_, _) => RestoreRequested?.Invoke(this, EventArgs.Empty));
        _markItem = new ToolStripMenuItem("Marcar Travamento (Ctrl+Shift+M)", null, (_, _) => MarkRequested?.Invoke(this, EventArgs.Empty));
        _stopItem = new ToolStripMenuItem("Parar e Gerar Relatório", null, (_, _) => StopReportRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(_markItem);
        menu.Items.Add(_stopItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "GameSentinel — Monitor de Jogos",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => RestoreRequested?.Invoke(this, EventArgs.Empty);
        UpdateMonitoringState(false);
    }

    public void UpdateMonitoringState(bool isMonitoring)
    {
        _markItem.Enabled = isMonitoring;
        _stopItem.Enabled = isMonitoring;
        _notifyIcon.Text = isMonitoring
            ? "GameSentinel — Monitorando em segundo plano"
            : "GameSentinel — Pronto";
    }

    public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        try { _notifyIcon.ShowBalloonTip(2500, title, text, icon); } catch { }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}
