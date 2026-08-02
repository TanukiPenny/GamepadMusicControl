using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace GamepadMusicControl;

/// <summary>
/// Paints the DWM caption to match the window background. Needs Windows 11 build 22000+; older
/// builds reject the attributes and keep the default caption, which is why the results are ignored.
/// </summary>
internal static class TitleBar
{
    private const int UseImmersiveDarkMode = 20;
    private const int BorderColor = 34;
    private const int CaptionColor = 35;
    private const int TextColor = 36;

    /// <summary>Call once the window has an HWND — <see cref="Window.SourceInitialized"/> or later.</summary>
    public static void Apply(Window window, Color background, Color text)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        // Without this the system still draws the caption buttons for a light theme.
        var dark = 1;
        DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref dark, sizeof(int));

        var caption = ToColorRef(background);
        DwmSetWindowAttribute(hwnd, CaptionColor, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, BorderColor, ref caption, sizeof(int));

        var captionText = ToColorRef(text);
        DwmSetWindowAttribute(hwnd, TextColor, ref captionText, sizeof(int));
    }

    /// <summary>COLORREF is 0x00BBGGRR — the reverse of the usual RGB packing.</summary>
    private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
