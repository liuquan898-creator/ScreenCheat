using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>
/// A 32-bit top-down DIB section selected into its own memory DC, wrapped by a GDI+ bitmap over
/// the same pixels: GDI can BitBlt from it quickly and GDI+ can draw on or copy out of it.
/// </summary>
internal sealed class DibBitmap : IDisposable
{
    private readonly IntPtr _dib;
    private readonly IntPtr _oldBitmap;

    public DibBitmap(Size size)
    {
        Size = size;
        IntPtr screen = GetDC(IntPtr.Zero);
        try
        {
            Dc = CreateCompatibleDC(screen);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screen);
        }

        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = size.Width,
            biHeight = -size.Height, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        _dib = CreateDIBSection(Dc, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero)
        {
            DeleteDC(Dc);
            throw new Win32Exception("CreateDIBSection failed");
        }
        _oldBitmap = SelectObject(Dc, _dib);
        // Rgb, not Argb: GDI leaves the alpha byte at 0, which must not read as "transparent".
        Bitmap = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppRgb, bits);
    }

    public Size Size { get; }

    /// <summary>Memory DC with the DIB selected, for BitBlt in either direction.</summary>
    public IntPtr Dc { get; }

    /// <summary>GDI+ view of the same pixels. Valid until Dispose.</summary>
    public Bitmap Bitmap { get; }

    public void Dispose()
    {
        Bitmap.Dispose();
        SelectObject(Dc, _oldBitmap);
        DeleteObject(_dib);
        DeleteDC(Dc);
    }
}
