using System.Windows;
using System.Windows.Media.Imaging;
using PadinaDesign;

namespace NtfyBar.App;

/// <summary>What the shared look has no part for: this app's indigo and the colours of a message's priority (the Mac app's values).</summary>
internal static class Theme
{
    public const string Info = "NB.Info", Warning = "NB.Warning", Critical = "NB.Critical", Success = "NB.Success", OnSignal = "NB.SignalInk";

    /// <param name="dark">null: as Windows is. Set for pictures.</param>
    public static void Start(Application app, bool? dark = null)
    {
        PDLook.Add(Info, 0x006A85, 0x3DE1FF);
        PDLook.Add(Warning, 0x9A5B00, 0xFFB224);
        PDLook.Add(Critical, 0xC41E17, 0xFF5A4E);
        PDLook.Add(Success, 0x1A7333, 0x59D97A);
        PDLook.Add(OnSignal, 0xFFFFFF, 0x0D1221);
        PDLook.Start(app, "NtfyBar", new PDAccent(0x4A41BD, 0xB4BCFF), Picture(), dark);
    }

    private static BitmapFrame Picture()
    {
        using var stream = Resource();
        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        return decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
    }

    /// <summary>The tray icon at the size Windows asks for, with an unread badge.</summary>
    public static System.Drawing.Icon Tray(int count, bool urgent)
    {
        var size = System.Windows.Forms.SystemInformation.SmallIconSize;
        using var stream = Resource();
        using var icon = new System.Drawing.Icon(stream, size);
        if (count == 0) return (System.Drawing.Icon)icon.Clone();
        using var picture = icon.ToBitmap();
        using (var g = System.Drawing.Graphics.FromImage(picture))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var number = count > 9 ? "9+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var numbered = size.Width >= 16 && size.Height >= 16;
            float height = numbered ? Math.Max(10, size.Height * 0.56f) : size.Height * 0.5f;
            float width = height + (numbered && count > 9 ? 4 : 0);
            float left = size.Width - width;
            using var edge = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            using var fill = new System.Drawing.SolidBrush(urgent
                ? System.Drawing.Color.FromArgb(0xBE, 0x28, 0x21) : System.Drawing.Color.FromArgb(0x4A, 0x41, 0xBD));
            g.FillEllipse(edge, left, 0, width, height);
            g.FillEllipse(fill, left + 0.8f, 0.8f, width - 1.6f, height - 1.6f);
            if (numbered)
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using var font = new System.Drawing.Font("Segoe UI", height * 0.72f, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
                using var format = new System.Drawing.StringFormat
                {
                    Alignment = System.Drawing.StringAlignment.Center,
                    LineAlignment = System.Drawing.StringAlignment.Center,
                };
                g.DrawString(number, font, edge, new System.Drawing.RectangleF(left, 0, width, height), format);
            }
        }
        var handle = picture.GetHicon();
        try
        {
            using var made = System.Drawing.Icon.FromHandle(handle);
            return (System.Drawing.Icon)made.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static Stream Resource() => typeof(Theme).Assembly.GetManifestResourceStream("NtfyBar.ico")!;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint handle);
}
