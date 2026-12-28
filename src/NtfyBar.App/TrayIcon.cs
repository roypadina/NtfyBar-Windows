using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using PadinaDesign;
using Forms = System.Windows.Forms;

namespace NtfyBar.App;

/// <summary>Notification area icon with a configurable primary and secondary click.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon = new();
    private readonly Func<IEnumerable<PDMenuEntry?>> _entries;
    private Window? _anchor;
    private System.Drawing.Icon _image;

    public TrayIcon(System.Drawing.Icon icon, Action<bool> click, Func<IEnumerable<PDMenuEntry?>> entries)
    {
        _entries = entries;
        _icon.Icon = _image = icon;
        _icon.Text = PDLook.AppName;
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button is Forms.MouseButtons.Left or Forms.MouseButtons.Right) click(e.Button == Forms.MouseButtons.Right);
        };
        _icon.Visible = true;
    }

    public DateTime PanelClosed { get; set; } = DateTime.MinValue;

    public string Tip { set => _icon.Text = value.Length <= 127 ? value : value[..126] + "…"; }

    public System.Drawing.Icon Icon
    {
        set
        {
            _icon.Icon = value;
            _image.Dispose();
            _image = value;
        }
    }

    public void ShowAgain() => (_icon.Visible, _icon.Visible) = (false, true);

    public void OpenMenu()
    {
        // A foreground owner lets Windows close the menu when the user clicks away.
        _anchor ??= new Window
        {
            Width = 1, Height = 1, WindowStyle = WindowStyle.None, AllowsTransparency = true, Opacity = 0,
            ShowInTaskbar = false, Left = -32000, Top = -32000, Title = PDLook.AppName + " menu",
        };
        var anchor = _anchor;
        anchor.Show();
        anchor.Activate();
        SetForegroundWindow(new WindowInteropHelper(anchor).Handle);
        var menu = PDMenu.Make(_entries());
        menu.Placement = PlacementMode.MousePoint;
        void Away(object? sender, EventArgs e) => menu.IsOpen = false;
        anchor.Deactivated += Away;
        menu.Closed += (_, _) =>
        {
            anchor.Deactivated -= Away;
            anchor.Hide();
        };
        menu.IsOpen = true;
        menu.Focus();
    }

    public void Dispose()
    {
        _icon.Dispose();
        _image.Dispose();
        _anchor?.Close();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint handle);
}
