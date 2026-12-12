using System.Runtime.InteropServices;
using iTask.WindowsIntegration;

namespace iTask.Utilities;

/// <summary>
/// Looks at what is really on screen where one of our bars is: after some wakes a bar has shown up
/// solid black, without iTask noticing anything wrong. Reads the screen (what the compositor shows),
/// not our own idea of what we drew.
/// </summary>
public static class BlackCheck
{
    /// <summary>Share of sampled pixels that are (nearly) pure black, 0–1; null if the screen couldn't be read.</summary>
    public static double? BlackShare(RECT r)
    {
        if (r.Width <= 0 || r.Height <= 0)
            return null;
        IntPtr screen = IntPtr.Zero, dc = IntPtr.Zero, bitmap = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            screen = GetDC(IntPtr.Zero);
            dc = CreateCompatibleDC(screen);
            var info = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = r.Width, biHeight = -r.Height,
                biPlanes = 1, biBitCount = 32,
            };
            bitmap = CreateDIBSection(dc, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero)
                return null;
            old = SelectObject(dc, bitmap);
            if (!BitBlt(dc, 0, 0, r.Width, r.Height, screen, r.Left, r.Top, 0x00CC0020 /* SRCCOPY */))
                return null;
            var pixels = new int[r.Width * r.Height];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            int black = 0, total = 0;
            for (int i = 0; i < pixels.Length; i += 7)
            {
                int p = pixels[i];
                total++;
                if ((p & 0xFF) < 8 && ((p >> 8) & 0xFF) < 8 && ((p >> 16) & 0xFF) < 8)
                    black++;
            }
            return total == 0 ? null : black / (double)total;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(dc, old);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (dc != IntPtr.Zero) DeleteDC(dc);
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>False while the screen shows the lock screen or a UAC prompt (reads as black then).</summary>
    public static bool DesktopIsOurs()
    {
        var desktop = OpenInputDesktop(0, false, 0x0100 /* DESKTOP_SWITCHDESKTOP */);
        if (desktop == IntPtr.Zero)
            return false;
        CloseDesktop(desktop);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
}
