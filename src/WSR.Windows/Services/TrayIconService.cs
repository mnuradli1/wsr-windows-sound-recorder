using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace WSR.Windows.Services;

internal sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon notifyIcon;
    private readonly Forms.ContextMenuStrip menu;
    private readonly Forms.ToolStripMenuItem toggleItem;
    private readonly Forms.ToolStripMenuItem showItem;
    private readonly Forms.ToolStripMenuItem exitItem;
    private readonly Icon idleIcon;
    private readonly Icon recordingIcon;
    private bool isRecording;

    public TrayIconService()
    {
        toggleItem = new Forms.ToolStripMenuItem();
        toggleItem.Click += (_, _) => ToggleRecordingRequested?.Invoke();

        showItem = new Forms.ToolStripMenuItem();
        showItem.Click += (_, _) => ShowRequested?.Invoke();
        exitItem = new Forms.ToolStripMenuItem();
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu = new Forms.ContextMenuStrip();
        menu.Items.Add(showItem);
        menu.Items.Add(toggleItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        var extractedIcon = Environment.ProcessPath is { } processPath
            ? Icon.ExtractAssociatedIcon(processPath)
            : null;
        idleIcon = (Icon)(extractedIcon ?? SystemIcons.Application).Clone();
        extractedIcon?.Dispose();
        recordingIcon = CreateRecordingIcon(idleIcon);
        notifyIcon = new Forms.NotifyIcon
        {
            Icon = idleIcon,
            ContextMenuStrip = menu,
            Visible = true
        };
        notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke();
        LocalizationService.Current.CultureChanged += OnCultureChanged;
        RefreshText();
    }

    public event Action? ShowRequested;
    public event Action? ToggleRecordingRequested;
    public event Action? ExitRequested;

    public void UpdateRecordingState(bool value)
    {
        isRecording = value;
        notifyIcon.Icon = value ? recordingIcon : idleIcon;
        RefreshText();
    }

    public void ShowBalloon(string title, string message)
    {
        notifyIcon.BalloonTipTitle = title;
        notifyIcon.BalloonTipText = message;
        notifyIcon.BalloonTipIcon = Forms.ToolTipIcon.Info;
        notifyIcon.ShowBalloonTip(2500);
    }

    public void Dispose()
    {
        LocalizationService.Current.CultureChanged -= OnCultureChanged;
        notifyIcon.Visible = false;
        notifyIcon.Dispose();
        menu.Dispose();
        recordingIcon.Dispose();
        idleIcon.Dispose();
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        RefreshText();
    }

    private void RefreshText()
    {
        showItem.Text = LocalizationService.Current.Get("TrayShowWsr");
        exitItem.Text = LocalizationService.Current.Get("TrayExit");
        toggleItem.Text = LocalizationService.Current.Get(isRecording ? "TrayStopRecording" : "StartRecording");
        notifyIcon.Text = LocalizationService.Current.Get(isRecording ? "TrayRecordingTitle" : "AppTitle");
    }

    private static Icon CreateRecordingIcon(Icon baseIcon)
    {
        const int size = 32;
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Transparent);
            graphics.DrawIcon(baseIcon, new Rectangle(0, 0, size, size));
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var border = new SolidBrush(Color.White);
            using var badge = new SolidBrush(Color.FromArgb(220, 38, 38));
            graphics.FillEllipse(border, 17, 17, 15, 15);
            graphics.FillEllipse(badge, 19, 19, 11, 11);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            _ = DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);
}
