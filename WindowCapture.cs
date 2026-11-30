using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScreenCheat;

/// <summary>
/// Captures individual windows with Windows.Graphics.Capture. Per-window capture takes each
/// window's own surface from the compositor, so the protection overlays (which only black out
/// whole-screen capture) do not affect it, and layered, DirectX and DPI-scaled windows come out
/// exactly as they are displayed.
/// </summary>
/// <remarks>
/// The WinRT interfaces are called through their raw vtables: the managed projection would add a
/// 26 MB assembly to a tool that is otherwise a few hundred KB. Slot numbers and IIDs come from
/// Windows.Graphics.winmd (slots 0–5 of every WinRT interface are IUnknown and IInspectable).
/// </remarks>
internal static unsafe class WindowCapture
{
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IDirect3D11CaptureFramePoolStatics2 = new("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
    private static readonly Guid IID_IGraphicsCaptureSession2 = new("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
    private static readonly Guid IID_IGraphicsCaptureSession3 = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
    private static readonly Guid IID_IClosable = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");
    private static readonly Guid IID_IDirect3DDevice = new("A37624AB-8D5F-4650-9D3E-9EAE3D9BC670");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IID_IDXGIDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private const int B8G8R8A8UIntNormalized = 87; // DirectXPixelFormat / DXGI_FORMAT_B8G8R8A8_UNORM

    /// <summary>
    /// Captures each window once. An entry is null where that window could not be captured
    /// (capture refused, window gone, no frame within the timeout).
    /// </summary>
    public static Bitmap?[] Capture(IReadOnlyList<IntPtr> windows, int timeoutMs = 1500)
    {
        var results = new Bitmap?[windows.Count];
        if (windows.Count == 0)
            return results;

        CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED); // S_FALSE if already; the thread ends soon anyway
        using Direct3D? d3d = Direct3D.TryCreate();
        if (d3d is null)
            return results;
        IntPtr itemInterop = GetFactory("Windows.Graphics.Capture.GraphicsCaptureItem", IID_IGraphicsCaptureItemInterop);
        IntPtr poolStatics = GetFactory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", IID_IDirect3D11CaptureFramePoolStatics2);
        var sessions = new Session?[windows.Count];
        try
        {
            if (itemInterop == IntPtr.Zero || poolStatics == IntPtr.Zero)
                return results;

            // Start every session first: each needs a compositor frame before its first capture
            // arrives, and they all wait for the same frames. Starting one is mostly a round trip
            // to the compositor, so they are started in parallel (the objects are free-threaded).
            IntPtr device = d3d.WinRtDevice;
            Parallel.For(0, windows.Count, i =>
            {
                CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
                sessions[i] = Session.TryStart(itemInterop, poolStatics, device, windows[i]);
            });

            int pending = sessions.Count(s => s is not null);
            long deadline = Environment.TickCount64 + timeoutMs;
            while (pending > 0 && Environment.TickCount64 < deadline)
            {
                for (int i = 0; i < sessions.Length; i++)
                {
                    Session? session = sessions[i];
                    if (session is null || session.Done)
                        continue;
                    if (session.TryTakeFrame(d3d, out results[i]))
                        pending--;
                }
                if (pending > 0)
                    Thread.Sleep(2);
            }
        }
        finally
        {
            foreach (Session? session in sessions)
                session?.Dispose();
            Release(itemInterop);
            Release(poolStatics);
        }
        return results;
    }

    /// <summary>One window's capture item, frame pool and session.</summary>
    private sealed class Session : IDisposable
    {
        private IntPtr _item, _pool, _session;

        public bool Done { get; private set; }

        public static Session? TryStart(IntPtr itemInterop, IntPtr poolStatics, IntPtr device, IntPtr window)
        {
            var s = new Session();
            try
            {
                Guid iid = IID_IGraphicsCaptureItem;
                IntPtr item;
                // IGraphicsCaptureItemInterop::CreateForWindow
                if (((delegate* unmanaged<IntPtr, IntPtr, Guid*, IntPtr*, int>)Slot(itemInterop, 3))(itemInterop, window, &iid, &item) < 0)
                    return null;
                s._item = item;

                SizeInt32 size;
                // IGraphicsCaptureItem::get_Size
                if (((delegate* unmanaged<IntPtr, SizeInt32*, int>)Slot(item, 7))(item, &size) < 0 || size.Width <= 0 || size.Height <= 0)
                    return null;

                IntPtr pool;
                // IDirect3D11CaptureFramePoolStatics2::CreateFreeThreaded: no dispatcher queue needed, frames are polled.
                if (((delegate* unmanaged<IntPtr, IntPtr, int, int, SizeInt32, IntPtr*, int>)Slot(poolStatics, 6))(poolStatics, device, B8G8R8A8UIntNormalized, 1, size, &pool) < 0)
                    return null;
                s._pool = pool;

                IntPtr session;
                // IDirect3D11CaptureFramePool::CreateCaptureSession
                if (((delegate* unmanaged<IntPtr, IntPtr, IntPtr*, int>)Slot(pool, 10))(pool, item, &session) < 0)
                    return null;
                s._session = session;

                // No cursor in the picture, and no yellow capture border (Windows 11). Older
                // systems lack these interfaces and keep the defaults.
                SetBool(session, IID_IGraphicsCaptureSession2, 7, false);
                SetBool(session, IID_IGraphicsCaptureSession3, 7, false);

                // IGraphicsCaptureSession::StartCapture
                if (((delegate* unmanaged<IntPtr, int>)Slot(session, 6))(session) < 0)
                    return null;

                Session started = s;
                s = null!;
                return started;
            }
            finally
            {
                s?.Dispose();
            }
        }

        /// <summary>True once this session is finished: a frame was read (bitmap set) or reading it failed.</summary>
        public bool TryTakeFrame(Direct3D d3d, out Bitmap? bitmap)
        {
            bitmap = null;
            IntPtr frame;
            // IDirect3D11CaptureFramePool::TryGetNextFrame: S_OK with null while nothing has arrived yet.
            if (((delegate* unmanaged<IntPtr, IntPtr*, int>)Slot(_pool, 7))(_pool, &frame) < 0)
            {
                Done = true;
                return true;
            }
            if (frame == IntPtr.Zero)
                return false;

            Done = true;
            IntPtr surface = IntPtr.Zero, access = IntPtr.Zero, texture = IntPtr.Zero;
            try
            {
                SizeInt32 content;
                // IDirect3D11CaptureFrame::get_ContentSize, get_Surface
                if (((delegate* unmanaged<IntPtr, SizeInt32*, int>)Slot(frame, 8))(frame, &content) < 0)
                    return true;
                if (((delegate* unmanaged<IntPtr, IntPtr*, int>)Slot(frame, 6))(frame, &surface) < 0)
                    return true;
                if (Marshal.QueryInterface(surface, in IID_IDirect3DDxgiInterfaceAccess, out access) < 0)
                    return true;
                Guid iid = IID_ID3D11Texture2D;
                // IDirect3DDxgiInterfaceAccess::GetInterface
                if (((delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)Slot(access, 3))(access, &iid, &texture) < 0)
                    return true;
                bitmap = d3d.Read(texture, content);
                return true;
            }
            finally
            {
                Release(texture);
                Release(access);
                Release(surface);
                Close(frame);
            }
        }

        public void Dispose()
        {
            Close(_session);
            Close(_pool);
            Release(_item);
            _session = _pool = _item = IntPtr.Zero;
        }
    }

    /// <summary>The D3D11 device frames are delivered on, and reading them back to memory.</summary>
    private sealed class Direct3D : IDisposable
    {
        private IntPtr _device, _context;

        /// <summary>The same device as a WinRT IDirect3DDevice, for the frame pool.</summary>
        public IntPtr WinRtDevice { get; private set; }

        public static Direct3D? TryCreate()
        {
            var d = new Direct3D();
            try
            {
                const uint BgraSupport = 0x20;
                const uint SdkVersion = 7;
                IntPtr device = IntPtr.Zero, context = IntPtr.Zero;
                int hr = -1;
                foreach (int driverType in new[] { 1 /* hardware */, 5 /* WARP */ })
                {
                    hr = D3D11CreateDevice(IntPtr.Zero, driverType, IntPtr.Zero, BgraSupport, IntPtr.Zero, 0, SdkVersion, out device, out _, out context);
                    if (hr >= 0)
                        break;
                }
                if (hr < 0)
                    return null;
                d._device = device;
                d._context = context;

                if (Marshal.QueryInterface(device, in IID_IDXGIDevice, out IntPtr dxgi) < 0)
                    return null;
                hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi, out IntPtr inspectable);
                Release(dxgi);
                if (hr < 0)
                    return null;
                hr = Marshal.QueryInterface(inspectable, in IID_IDirect3DDevice, out IntPtr winRtDevice);
                Release(inspectable);
                if (hr < 0)
                    return null;
                d.WinRtDevice = winRtDevice;

                Direct3D created = d;
                d = null!;
                return created;
            }
            finally
            {
                d?.Dispose();
            }
        }

        /// <summary>Copies the top-left <paramref name="content"/> of a GPU texture into a premultiplied bitmap.</summary>
        public Bitmap? Read(IntPtr texture, SizeInt32 content)
        {
            D3D11_TEXTURE2D_DESC desc;
            ((delegate* unmanaged<IntPtr, D3D11_TEXTURE2D_DESC*, void>)Slot(texture, 10))(texture, &desc); // ID3D11Texture2D::GetDesc
            int width = (int)Math.Min((uint)content.Width, desc.Width);
            int height = (int)Math.Min((uint)content.Height, desc.Height);
            if (width <= 0 || height <= 0)
                return null;

            desc.MipLevels = 1;
            desc.ArraySize = 1;
            desc.SampleCount = 1;
            desc.SampleQuality = 0;
            desc.Usage = 3;              // D3D11_USAGE_STAGING
            desc.BindFlags = 0;
            desc.CPUAccessFlags = 0x20000; // D3D11_CPU_ACCESS_READ
            desc.MiscFlags = 0;
            IntPtr staging;
            // ID3D11Device::CreateTexture2D
            if (((delegate* unmanaged<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)Slot(_device, 5))(_device, &desc, IntPtr.Zero, &staging) < 0)
                return null;
            try
            {
                ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)Slot(_context, 47))(_context, staging, texture); // CopyResource
                D3D11_MAPPED_SUBRESOURCE mapped;
                // ID3D11DeviceContext::Map, D3D11_MAP_READ
                if (((delegate* unmanaged<IntPtr, IntPtr, uint, int, uint, D3D11_MAPPED_SUBRESOURCE*, int>)Slot(_context, 14))(_context, staging, 0, 1, 0, &mapped) < 0)
                    return null;
                try
                {
                    var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
                    BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        for (int y = 0; y < height; y++)
                        {
                            Buffer.MemoryCopy((byte*)mapped.pData + (long)y * mapped.RowPitch,
                                (byte*)data.Scan0 + (long)y * data.Stride, data.Stride, width * 4);
                        }
                    }
                    finally
                    {
                        bitmap.UnlockBits(data);
                    }
                    return bitmap;
                }
                finally
                {
                    ((delegate* unmanaged<IntPtr, IntPtr, uint, void>)Slot(_context, 15))(_context, staging, 0); // Unmap
                }
            }
            finally
            {
                Release(staging);
            }
        }

        public void Dispose()
        {
            Release(WinRtDevice);
            Release(_context);
            Release(_device);
            WinRtDevice = _context = _device = IntPtr.Zero;
        }
    }

    private static void* Slot(IntPtr comObject, int index) => (*(void***)comObject)[index];

    /// <summary>Calls a boolean property setter on an optional interface of <paramref name="obj"/>; ignores failure.</summary>
    private static void SetBool(IntPtr obj, Guid iid, int slot, bool value)
    {
        if (Marshal.QueryInterface(obj, in iid, out IntPtr itf) < 0)
            return;
        ((delegate* unmanaged<IntPtr, byte, int>)Slot(itf, slot))(itf, value ? (byte)1 : (byte)0);
        Release(itf);
    }

    /// <summary>IClosable::Close, then release our reference.</summary>
    private static void Close(IntPtr obj)
    {
        if (obj == IntPtr.Zero)
            return;
        if (Marshal.QueryInterface(obj, in IID_IClosable, out IntPtr closable) >= 0)
        {
            ((delegate* unmanaged<IntPtr, int>)Slot(closable, 6))(closable);
            Release(closable);
        }
        Release(obj);
    }

    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero)
            Marshal.Release(obj);
    }

    private static IntPtr GetFactory(string className, Guid iid)
    {
        if (WindowsCreateString(className, (uint)className.Length, out IntPtr name) < 0)
            return IntPtr.Zero;
        try
        {
            return RoGetActivationFactory(name, in iid, out IntPtr factory) < 0 ? IntPtr.Zero : factory;
        }
        finally
        {
            WindowsDeleteString(name);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeInt32
    {
        public int Width, Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public void* pData;
        public uint RowPitch, DepthPitch;
    }

    private const uint COINIT_MULTITHREADED = 0x0;

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr classId, in Guid iid, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
}
