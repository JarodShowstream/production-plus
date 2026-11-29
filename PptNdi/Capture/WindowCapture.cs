using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace PptNdi.Capture;

/// <summary>Windows.Graphics.Capture of a single window (the PowerPoint slide show), GPU -> CPU BGRA.</summary>
public sealed unsafe class WindowCapture : IDisposable
{
    public delegate void FrameHandler(IntPtr data, int width, int height, int stride);

    private readonly FrameHandler _onFrame;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private SizeInt32 _poolSize;
    private ID3D11Texture2D? _staging;
    private readonly object _gate = new();
    private bool _disposed;

    public IntPtr Hwnd { get; }
    public event Action? Closed;
    public long FramesCaptured;
    public int Width => _poolSize.Width;
    public int Height => _poolSize.Height;

    public WindowCapture(IntPtr hwnd, FrameHandler onFrame)
    {
        Hwnd = hwnd;
        _onFrame = onFrame;
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out _device!).CheckError();
        _ctx = _device.ImmediateContext;
        _winrtDevice = CreateWinRTDevice(_device);
        _item = CreateItemForWindow(hwnd);
        _item.Closed += (_, _) => Closed?.Invoke();
        _poolSize = _item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        try { _session.IsCursorCaptureEnabled = false; } catch { }
        try { _session.IsBorderRequired = false; } catch { }
        _session.StartCapture();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_gate)
        {
            if (_disposed) return;
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;
            var size = frame.ContentSize;
            bool resized = size.Width != _poolSize.Width || size.Height != _poolSize.Height;
            if (size.Width > 0 && size.Height > 0)
            {
                using var tex = GetTexture(frame.Surface);
                var desc = tex.Description;
                int w = Math.Min(size.Width, (int)desc.Width), h = Math.Min(size.Height, (int)desc.Height);
                if (_staging == null || _staging.Description.Width != desc.Width || _staging.Description.Height != desc.Height)
                {
                    _staging?.Dispose();
                    _staging = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = desc.Width, Height = desc.Height, MipLevels = 1, ArraySize = 1, Format = desc.Format,
                        SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None
                    });
                }
                _ctx.CopyResource(_staging, tex);
                var map = _ctx.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try { _onFrame(map.DataPointer, w, h, (int)map.RowPitch); }
                finally { _ctx.Unmap(_staging, 0); }
                FramesCaptured++;
            }
            if (resized && size.Width > 0 && size.Height > 0)
            {
                _poolSize = size;
                _pool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _session.Dispose(); } catch { }
        try { _pool.Dispose(); } catch { }
        _staging?.Dispose();
        _ctx.Dispose();
        _device.Dispose();
    }

    // ---------- interop ----------
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string s, int len, out IntPtr h);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr h);
    [DllImport("d3d11.dll", ExactSpelling = true)] private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private static IDirect3DDevice CreateWinRTDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var p));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(p); }
        finally { Marshal.Release(p); }
    }

    private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(cls, cls.Length, out var hs));
        IntPtr interop;
        try
        {
            var iid = IID_IGraphicsCaptureItemInterop;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hs, ref iid, out interop));
        }
        finally { WindowsDeleteString(hs); }
        try
        {
            var iidItem = IID_IGraphicsCaptureItem;
            IntPtr result;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)(*(void***)interop)[3];
            Marshal.ThrowExceptionForHR(fn(interop, hwnd, &iidItem, &result));
            try { return GraphicsCaptureItem.FromAbi(result); }
            finally { Marshal.Release(result); }
        }
        finally { Marshal.Release(interop); }
    }

    private static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        IntPtr unk = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unk, in IID_IDirect3DDxgiInterfaceAccess, out var access));
            try
            {
                var iid = IID_ID3D11Texture2D;
                IntPtr tex;
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(void***)access)[3];
                Marshal.ThrowExceptionForHR(fn(access, &iid, &tex));
                return new ID3D11Texture2D(tex);
            }
            finally { Marshal.Release(access); }
        }
        finally { Marshal.Release(unk); }
    }
}
