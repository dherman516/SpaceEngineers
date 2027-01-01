// _probe/vvirt - Vortice Direct3D12 device + swapchain + frame-loop probe (Issue #51)
// No geometry: proves the typed Vortice 3.9.0 integration works and measures startup time.
// Public API mirrors GpuSceneRenderer: Start(), Render(Action draw), Dispose().

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace vvirt;

internal static class Native
{
    public const uint SW_HIDE = 0;
    public const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern ushort RegisterClassEx(ref WNDCLASSEX lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent,
        IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, uint nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    public static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}

internal sealed class GpuProbe : IDisposable
{
    private const int BufferCount = 2;
    private const uint Width = 640;
    private const uint Height = 480;

    private IDXGIFactory2 _factory;
    private IDXGIAdapter1 _adapter;
    private ID3D12Device _device;
    private ID3D12CommandQueue _queue;
    private ID3D12CommandAllocator _allocator;
    private ID3D12GraphicsCommandList _cmdList;
    private ID3D12Fence _fence;
    private ID3D12DescriptorHeap _rtvHeap;
    private ID3D12DescriptorHeap _dsvHeap;
    private IDXGISwapChain1 _swapChain;
    private ID3D12Resource _depthResource;
    private IntPtr _hwnd;
    private bool _started;
    private bool _disposed;
    private ulong _fenceValue;
    private uint _frameIndex;

    public bool Available { get; private set; }
    public string Status { get; private set; } = "not initialized";
    public ID3D12GraphicsCommandList CommandList => _cmdList;
    public uint CurrentBackBufferIndex => _swapChain?.CurrentBackBufferIndex ?? 0;

    public void Start()
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            _factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(debug: false);
            var result = _factory.EnumAdapters1(out _adapter, 0);
            if (!result.Succeeded || _adapter == null)
                throw new InvalidOperationException($"EnumAdapters1 failed: {result}");

            _device = D3D12.D3D12CreateDevice<ID3D12Device>(_adapter, FeatureLevel.Level_11_0);
            _queue = _device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
            _allocator = _device.CreateCommandAllocator(CommandListType.Direct);
            _cmdList = _device.CreateCommandList(CommandListType.Direct, _allocator, null);
            _fence = _device.CreateFence(0, FenceFlags.None);

            _rtvHeap = _device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.RenderTargetView, BufferCount, DescriptorHeapFlags.None, 0));
            _dsvHeap = _device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.DepthStencilView, 1, DescriptorHeapFlags.None, 0));

            _depthResource = _device.CreateResource(
                HeapProperties.DefaultHeapProperties,
                ResourceDescription.Texture2D(Format.D32_Float, Width, Height, 1, new SampleDescription(1, 0)),
                ResourceStates.DepthWrite, null);

            _hwnd = CreateHiddenWindow();
            var desc = new SwapChainDescription1
            {
                Width = Width,
                Height = Height,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = BufferCount,
                SampleDescription = new SampleDescription(1, 0),
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Unspecified,
                Flags = SwapChainFlags.None,
            };
            _swapChain = _factory.CreateSwapChainForHwnd(_device, _hwnd, desc, null, null);

            CreateViews();
            Available = true;
            _started = true;
            stopwatch.Stop();
            Status = $"initialized in {stopwatch.ElapsedMilliseconds} ms";
            Console.WriteLine($"[probe] Start() ok: {Status}");
        }
        catch (Exception ex)
        {
            Available = false;
            Status = $"Start() failed: {ex.Message}";
            Console.WriteLine($"[probe] {Status}");
            Dispose();
        }
    }

    private void CreateViews()
    {
        var rtvStart = _rtvHeap.GetCpuDescriptorHandleForHeapStart();
        var rtvIncrement = _rtvHeap.GetDescriptorHandleIncrementSize();
        for (uint i = 0; i < BufferCount; i++)
        {
            var backBuffer = _swapChain.GetBuffer<ID3D12Resource>(i);
            _device.CreateRenderTargetView(backBuffer, null, rtvStart + (int)(i * rtvIncrement));
        }

        var dsvStart = _dsvHeap.GetCpuDescriptorHandleForHeapStart();
        _device.CreateDepthStencilView(_depthResource, null, dsvStart);
    }

    public void Render(Action draw)
    {
        if (!_started || _disposed) return;
        var frameStopwatch = Stopwatch.StartNew();

        _allocator.Reset();
        _cmdList.Reset(_allocator);
        _cmdList.SetDescriptorHeaps(new[] { _rtvHeap, _dsvHeap });
        _cmdList.RSSetViewport(new Viewport((float)Width, (float)Height));
        _cmdList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        uint backBufferIndex = _swapChain.CurrentBackBufferIndex;
        var backBuffer = _swapChain.GetBuffer<ID3D12Resource>(backBufferIndex);
        var rtvHandle = _rtvHeap.GetCpuDescriptorHandleForHeapStart()
            + (int)(backBufferIndex * _rtvHeap.GetDescriptorHandleIncrementSize());
        var dsvHandle = _dsvHeap.GetCpuDescriptorHandleForHeapStart();

        _cmdList.ResourceBarrierTransition(backBuffer, ResourceStates.Present, ResourceStates.RenderTarget, 0, ResourceBarrierFlags.None);
        _cmdList.ClearRenderTargetView(rtvHandle, new Color4(0.10f, 0.20f, 0.35f, 1.0f));
        _cmdList.ClearDepthStencilView(dsvHandle, DepthStencilClearFlags.All, 1.0f, 0);

        draw?.Invoke();

        _cmdList.ResourceBarrierTransition(backBuffer, ResourceStates.RenderTarget, ResourceStates.Present, 0, ResourceBarrierFlags.None);
        _cmdList.Close();
        _queue.ExecuteCommandLists(new ID3D12CommandList[] { _cmdList });
        _swapChain.Present(1);

        _fenceValue++;
        _queue.Signal(_fence, _fenceValue);
        WaitForFence();

        frameStopwatch.Stop();
        if (_frameIndex < 5 || _frameIndex % 30 == 0)
            Console.WriteLine($"[probe] frame {_frameIndex}: {frameStopwatch.Elapsed.TotalMilliseconds:F2} ms");
        _frameIndex++;
    }

    private void WaitForFence()
    {
        while (_fence.CompletedValue < _fenceValue)
            Thread.Sleep(1);
    }

    private static IntPtr CreateHiddenWindow()
    {
        var wndClass = new Native.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate<Native.WndProcDelegate>(WndProc),
            hInstance = Process.GetCurrentProcess().MainModule.BaseAddress,
            lpszClassName = "VvirtProbeWindow",
        };
        if (Native.RegisterClassEx(ref wndClass) == 0)
            throw new InvalidOperationException($"RegisterClassEx failed: {Marshal.GetLastWin32Error()}");

        var hwnd = Native.CreateWindowExW(0, wndClass.lpszClassName, "vvirt probe", Native.WS_OVERLAPPEDWINDOW,
            0, 0, (int)Width, (int)Height, IntPtr.Zero, IntPtr.Zero, wndClass.hInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowExW failed: {Marshal.GetLastWin32Error()}");
        Native.ShowWindow(hwnd, Native.SW_HIDE);
        return hwnd;
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        => Native.DefWindowProc(hWnd, msg, wParam, lParam);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _started = false;

        try
        {
            if (_queue != null && _fence != null)
            {
                _fenceValue++;
                _queue.Signal(_fence, _fenceValue);
                WaitForFence();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[probe] final fence wait failed: {ex.Message}");
        }

        _cmdList?.Dispose();
        _allocator?.Dispose();
        _queue?.Dispose();
        _fence?.Dispose();
        _rtvHeap?.Dispose();
        _dsvHeap?.Dispose();
        _depthResource?.Dispose();
        _swapChain?.Dispose();
        _device?.Dispose();
        _adapter?.Dispose();
        _factory?.Dispose();
        if (_hwnd != IntPtr.Zero) Native.DestroyWindow(_hwnd);
        GC.SuppressFinalize(this);
        Console.WriteLine("[probe] Dispose() complete");
    }

    ~GpuProbe() => Dispose();
}

internal static class Program
{
    private static void Main()
    {
        Console.WriteLine("=== Vortice Direct3D12 device + swapchain + frame-loop probe (Issue #51) ===");
        var probe = new GpuProbe();
        probe.Start();
        if (!probe.Available)
        {
            Console.WriteLine("[probe] aborted: device unavailable");
            return;
        }

        var frameCount = 30;
        var total = Stopwatch.StartNew();
        for (int i = 0; i < frameCount; i++)
            probe.Render(null);
        total.Stop();
        Console.WriteLine($"[probe] {frameCount} frames in {total.Elapsed.TotalMilliseconds:F1} ms " +
                          $"({total.Elapsed.TotalMilliseconds / frameCount:F2} ms/frame avg)");

        probe.Dispose();
        Console.WriteLine("[probe] done");
    }
}



