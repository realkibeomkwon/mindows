using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Mindows;

/// <summary>
/// Large shell icons for exe paths, shell:AppsFolder items and shell folders, cached per path.
/// The cache and <see cref="Arrived"/> belong to the UI thread; <see cref="TryGet"/> loads on a background thread.
/// </summary>
static class IconLoader
{
    const int Size = 128;
    static readonly Dictionary<string, ImageSource?> cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> pending = new(StringComparer.OrdinalIgnoreCase);
    static readonly BlockingCollection<string> queue = new();
    static Dispatcher? ui;

    /// <summary>Raised on the UI thread each time an icon asked for with <see cref="TryGet"/> is loaded.</summary>
    public static event Action? Arrived;

    /// <summary>
    /// The icon if it is loaded (null when the path has none); otherwise false, and it loads in the background.
    /// At sign-in a single icon can take seconds, which would keep the bars from drawing.
    /// </summary>
    public static bool TryGet(string path, out ImageSource? image)
    {
        if (cache.TryGetValue(path, out image)) return true;
        if (pending.Add(path))
        {
            if (ui == null) StartLoader();
            queue.Add(path);
        }
        return false;
    }

    /// <summary>Loads the icon again in the background; the cached one stays until the new one arrives.</summary>
    public static void Reload(string path)
    {
        if (!pending.Add(path)) return;
        if (ui == null) StartLoader();
        queue.Add(path);
    }

    static void StartLoader()
    {
        var dispatcher = ui = Dispatcher.CurrentDispatcher;
        // Shell objects want an STA thread; the CLR's blocking wait below pumps COM messages for it.
        var thread = new Thread(() =>
        {
            foreach (var path in queue.GetConsumingEnumerable())
            {
                var image = Load(path); // frozen, so the UI thread can use it
                dispatcher.InvokeAsync(() =>
                {
                    cache[path] = image;
                    pending.Remove(path);
                    Arrived?.Invoke();
                });
            }
        }) { IsBackground = true, Name = "IconLoader" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbitmap);
    }

    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DIBSECTION { public BITMAP dsBm; public BITMAPINFOHEADER dsBmih; public uint dsBitfields0, dsBitfields1, dsBitfields2; public IntPtr dshSection; public uint dsOffset; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr bindCtx, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int size, out DIBSECTION dib);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, int[]? ids, uint count, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    public static ImageSource? Get(string path)
    {
        if (!cache.TryGetValue(path, out var image)) cache[path] = image = Load(path);
        return image;
    }

    /// <summary>Never throws: an icon the shell fails on counts as none, instead of ending Mindows from the loader thread.</summary>
    static ImageSource? Load(string path)
    {
        try { return Extract(path); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    static ImageSource? Extract(string path)
    {
        // The shell pads an exe icon without a 256px image to a 48px one centered in the frame; its own resource scales.
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var icons = new IntPtr[1];
            if (PrivateExtractIcons(path, 0, Size, Size, icons, null, 1, 0) is 1 && icons[0] != IntPtr.Zero)
                try
                {
                    var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icons[0], System.Windows.Int32Rect.Empty, null);
                    source.Freeze();
                    return source;
                }
                finally { DestroyIcon(icons[0]); }
        }
        IShellItemImageFactory factory;
        try { SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out factory); }
        catch (Exception e) when (e is COMException or FileNotFoundException or ArgumentException) { return null; }
        try
        {
            if (factory.GetImage(new SIZE { cx = Size, cy = Size }, 0x4 /* SIIGBF_ICONONLY */, out var hbm) != 0) return null;
            try { return ToBitmapSource(hbm); }
            finally { DeleteObject(hbm); }
        }
        finally { Marshal.ReleaseComObject(factory); }
    }

    /// <summary>Copies a 32bpp DIB section. CreateBitmapSourceFromHBitmap would drop the alpha channel.</summary>
    static BitmapSource? ToBitmapSource(IntPtr hbm)
    {
        if (GetObject(hbm, Marshal.SizeOf<DIBSECTION>(), out var dib) == 0) return null;
        var bm = dib.dsBm;
        if (bm.bmBits == IntPtr.Zero || bm.bmBitsPixel != 32) return null;
        int stride = bm.bmWidthBytes, height = bm.bmHeight;
        var pixels = new byte[stride * height];
        Marshal.Copy(bm.bmBits, pixels, 0, pixels.Length);

        // A positive biHeight means the rows are stored bottom-up.
        if (dib.dsBmih.biHeight > 0)
        {
            var row = new byte[stride];
            for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
            {
                Buffer.BlockCopy(pixels, top * stride, row, 0, stride);
                Buffer.BlockCopy(pixels, bottom * stride, pixels, top * stride, stride);
                Buffer.BlockCopy(row, 0, pixels, bottom * stride, stride);
            }
        }

        var format = AlphaFormat(pixels);
        if (GlyphTone(pixels) is byte tone)
            FillHoles(pixels, bm.bmWidth, height, stride, tone < 128 ? (byte)255 : (byte)0, format == PixelFormats.Pbgra32);
        var src = BitmapSource.Create(bm.bmWidth, height, 96, 96, format, null, pixels, stride);
        src.Freeze();
        return src;
    }

    /// <summary>
    /// Packaged apps with a transparent tile color (ChatGPT) ship only a single-tone glyph, whose holes show the dock through.
    /// Returns the glyph's gray level when every opaque pixel shares it and some pixels are fully clear.
    /// </summary>
    static byte? GlyphTone(byte[] bgra)
    {
        int tone = -1;
        bool clear = false;
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var a = bgra[i + 3];
            if (a == 0) { clear = true; continue; }
            if (a != 255) continue; // anti-aliased edges, premultiplied or not
            var r = bgra[i + 2];
            if (bgra[i] != r || bgra[i + 1] != r || (tone >= 0 && r != tone)) return null;
            tone = r;
        }
        return clear && tone >= 0 ? (byte)tone : null;
    }

    /// <summary>
    /// Fills the clear areas the glyph encloses with a contrasting color, so the dock no longer shows through them.
    /// The area outside the glyph stays clear; fully opaque pixels are the wall the outside flood stops at.
    /// </summary>
    static void FillHoles(byte[] bgra, int w, int h, int stride, byte fill, bool premultiplied)
    {
        var outside = new bool[w * h];
        var stack = new Stack<int>();
        for (var x = 0; x < w; x++) { stack.Push(x); stack.Push((h - 1) * w + x); }
        for (var y = 0; y < h; y++) { stack.Push(y * w); stack.Push(y * w + w - 1); }
        while (stack.Count > 0)
        {
            var p = stack.Pop();
            int x = p % w, y = p / w;
            if (outside[p] || bgra[y * stride + x * 4 + 3] == 255) continue;
            outside[p] = true;
            if (x > 0) stack.Push(p - 1);
            if (x < w - 1) stack.Push(p + 1);
            if (y > 0) stack.Push(p - w);
            if (y < h - 1) stack.Push(p + w);
        }
        for (var p = 0; p < outside.Length; p++)
        {
            int i = p / w * stride + p % w * 4, a = bgra[i + 3];
            if (outside[p] || a == 255) continue;
            // The glyph's anti-aliased inner edge composited over the fill color.
            for (var c = 0; c < 3; c++)
                bgra[i + c] = (byte)(((premultiplied ? bgra[i + c] * 255 : bgra[i + c] * a) + fill * (255 - a)) / 255);
            bgra[i + 3] = 255;
        }
    }

    /// <summary>
    /// Shell icons come back either premultiplied or with straight alpha; treating straight alpha
    /// as premultiplied leaves bright fringes. A color channel above its alpha can only be straight.
    /// Icons without any alpha are made opaque.
    /// </summary>
    static PixelFormat AlphaFormat(byte[] bgra)
    {
        bool straight = false, anyAlpha = false;
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var a = bgra[i + 3];
            anyAlpha |= a != 0;
            straight |= bgra[i] > a || bgra[i + 1] > a || bgra[i + 2] > a;
        }
        if (anyAlpha) return straight ? PixelFormats.Bgra32 : PixelFormats.Pbgra32;
        for (var i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
        return PixelFormats.Bgra32;
    }
}
