using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using ConsoleModePro.Services;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace ConsoleModePro.UI;

public sealed class TrayManager : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _contextMenu;
    private readonly Forms.ToolStripMenuItem _openMenuItem;
    private readonly Forms.ToolStripMenuItem _deactivateMenuItem;
    private readonly Forms.ToolStripMenuItem _openLogsMenuItem;
    private readonly Forms.ToolStripMenuItem _exitMenuItem;
    private readonly Drawing.Icon _idleIcon;
    private readonly Drawing.Icon _activeIcon;
    private readonly Drawing.Icon _warningIcon;
    private bool _disposed;

    public TrayManager(
        Action onOpenRequested,
        Action onDeactivateRequested,
        Action onOpenLogsRequested,
        Action onExitRequested)
    {
        _idleIcon = CreateTrayIcon(Drawing.Color.FromArgb(76, 201, 216));
        _activeIcon = CreateTrayIcon(Drawing.Color.FromArgb(34, 197, 139));
        _warningIcon = CreateTrayIcon(Drawing.Color.FromArgb(234, 179, 8));

        _openMenuItem = new Forms.ToolStripMenuItem("Open Cadence");
        _openMenuItem.Click += (_, _) => onOpenRequested();

        _deactivateMenuItem = new Forms.ToolStripMenuItem("Stop Session")
        {
            Enabled = false
        };
        _deactivateMenuItem.Click += (_, _) => onDeactivateRequested();

        _openLogsMenuItem = new Forms.ToolStripMenuItem("Open Logs Folder");
        _openLogsMenuItem.Click += (_, _) => onOpenLogsRequested();

        _exitMenuItem = new Forms.ToolStripMenuItem("Exit");
        _exitMenuItem.Click += (_, _) => onExitRequested();

        _contextMenu = new Forms.ContextMenuStrip();
        _contextMenu.Items.Add(_openMenuItem);
        _contextMenu.Items.Add(_deactivateMenuItem);
        _contextMenu.Items.Add(_openLogsMenuItem);
        _contextMenu.Items.Add(new Forms.ToolStripSeparator());
        _contextMenu.Items.Add(_exitMenuItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _idleIcon,
            Text = "Cadence - Ready",
            ContextMenuStrip = _contextMenu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => onOpenRequested();
    }

    public void UpdateStatus(SessionState state, string statusText)
    {
        if (_disposed)
        {
            return;
        }

        _deactivateMenuItem.Enabled = state != SessionState.Idle;

        bool isWarning = statusText.Contains("Warning", StringComparison.OrdinalIgnoreCase) ||
                         statusText.Contains("not running", StringComparison.OrdinalIgnoreCase) ||
                         statusText.Contains("Could not", StringComparison.OrdinalIgnoreCase) ||
                         statusText.Contains("Failed", StringComparison.OrdinalIgnoreCase);

        _notifyIcon.Icon = isWarning
            ? _warningIcon
            : (state != SessionState.Idle ? _activeIcon : _idleIcon);

        string tooltip = $"Cadence - {statusText}";
        if (tooltip.Length > 63)
        {
            tooltip = tooltip[..60] + "...";
        }

        _notifyIcon.Text = tooltip;
    }

    public void ShowNotification(string title, string message, bool isWarning = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _notifyIcon.ShowBalloonTip(
            2500,
            title,
            message,
            isWarning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _idleIcon.Dispose();
        _activeIcon.Dispose();
        _warningIcon.Dispose();
    }

    private static Drawing.Icon CreateTrayIcon(Drawing.Color dotColor)
    {
        using var bitmap = new Drawing.Bitmap(32, 32);
        using var g = Drawing.Graphics.FromImage(bitmap);
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.Clear(Drawing.Color.Transparent);

        bool drewEmbedded = false;
        try
        {
            using Stream? iconStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Cadence.ico");
            if (iconStream is not null)
            {
                using var baseIcon = new Drawing.Icon(iconStream, new Drawing.Size(32, 32));
                g.DrawIcon(baseIcon, new Drawing.Rectangle(0, 0, 32, 32));
                drewEmbedded = true;
            }
        }
        catch
        {
            drewEmbedded = false;
        }

        if (!drewEmbedded)
        {
            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(26, 30, 36));
            using var borderPen = new Drawing.Pen(Drawing.Color.FromArgb(76, 201, 216), 2f);
            g.FillRectangle(bgBrush, 2, 2, 28, 28);
            g.DrawRectangle(borderPen, 2, 2, 28, 28);
        }

        // Small crisp status dot in bottom-right corner
        using var outlineBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(16, 20, 26));
        using var dotBrush = new Drawing.SolidBrush(dotColor);
        g.FillEllipse(outlineBrush, 20, 20, 11, 11);
        g.FillEllipse(dotBrush, 21.5f, 21.5f, 8, 8);

        nint hIcon = bitmap.GetHicon();
        try
        {
            return (Drawing.Icon)Drawing.Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);
}
