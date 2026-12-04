using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using WinForms = System.Windows.Forms;

namespace TeleDisco.App.Services;

public sealed class TrayService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ToolStripMenuItem _openDriveItem;
    private readonly Icon _appIcon;
    private bool _disposed;

    public TrayService(
        Action onOpenWindow,
        Action onOpenDrive,
        Func<Task> onUnmountAndExit)
    {
        _appIcon = LoadEmbeddedAppIcon() ?? CreateTeleDiscoIcon();

        var menu = new WinForms.ContextMenuStrip();

        var openWindowItem = new WinForms.ToolStripMenuItem("Abrir TeleDisco");
        openWindowItem.Click += (_, _) => onOpenWindow();

        _openDriveItem = new WinForms.ToolStripMenuItem("Abrir Unidade (Desmontada)") { Enabled = false };
        _openDriveItem.Click += (_, _) => onOpenDrive();

        var exitItem = new WinForms.ToolStripMenuItem("Desmontar e Sair");
        exitItem.Click += async (_, _) => await onUnmountAndExit();

        menu.Items.Add(openWindowItem);
        menu.Items.Add(_openDriveItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "TeleDisco — Disco Virtual no Telegram",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                onOpenWindow();
            }
        };
    }

    public void UpdateMountStatus(bool isMounted, string? driveLetter)
    {
        if (_disposed)
        {
            return;
        }

        if (isMounted && !string.IsNullOrWhiteSpace(driveLetter))
        {
            _openDriveItem.Text = $"Abrir Unidade ({driveLetter}:\\)";
            _openDriveItem.Enabled = true;
            _notifyIcon.Text = $"TeleDisco — Montado em {driveLetter}:\\";
        }
        else
        {
            _openDriveItem.Text = "Abrir Unidade (Desmontada)";
            _openDriveItem.Enabled = false;
            _notifyIcon.Text = "TeleDisco — Desmontado";
        }
    }

    public void ShowBalloon(string title, string text)
    {
        if (!_disposed)
        {
            _notifyIcon.ShowBalloonTip(3000, title, text, WinForms.ToolTipIcon.Info);
        }
    }

    private static Icon? LoadEmbeddedAppIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/TeleDisco.ico", UriKind.Absolute);
            var resourceInfo = System.Windows.Application.GetResourceStream(uri);
            if (resourceInfo?.Stream is null)
            {
                return null;
            }

            using var stream = resourceInfo.Stream;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;
            return new Icon(ms, new Size(32, 32));
        }
        catch
        {
            return null;
        }
    }

    private static Icon CreateTeleDiscoIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(124, 58, 237));
        g.FillEllipse(bgBrush, 1, 1, 30, 30);

        using var borderPen = new Pen(Color.FromArgb(245, 158, 11), 1.6f);
        g.DrawEllipse(borderPen, 1.5f, 1.5f, 29, 29);

        using var font = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(Color.White);
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("TD", font, textBrush, new RectangleF(0, 1, 32, 30), sf);

        var hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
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
        _appIcon.Dispose();
    }
}
