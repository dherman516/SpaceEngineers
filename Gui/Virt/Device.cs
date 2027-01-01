// SE2SaveEditor.Gui - Vortice/Direct3D12 device + command layer (Issue #51)
// Typed Vortice 3.9.0 API only; no geometry. Mirrors GpuSceneRenderer: Start(), Render(Action draw), Dispose().
using System;
using System.Threading;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace SE2SaveEditor.Gui.Virt;

/// <summary>
/// Direct3D12 device abstraction for GPU rendering (Issue #51).
/// Device + command queue + allocator + command list + fence, no swapchain/geometry.
/// </summary>
public sealed class Device : IDisposable
{
    private IDXGIFactory2 _factory;
    private IDXGIAdapter1 _adapter;
    private ID3D12Device _device;
    private ID3D12CommandQueue _queue;
    private ID3D12CommandAllocator _allocator;
    private ID3D12GraphicsCommandList _cmdList;
    private ID3D12Fence _fence;
    private bool _started;
    private bool _disposed;
    private ulong _fenceValue;

    public bool Available { get; private set; }
    public string Status { get; private set; } = "not initialized";
    public ID3D12GraphicsCommandList CommandList => _cmdList;

    public Device() { }

    public void Start()
    {
        if (_started || _disposed) return;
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

            Available = true;
            _started = true;
            Status = "initialized";
        }
        catch (Exception ex)
        {
            Available = false;
            Status = $"Start() failed: {ex.Message}";
        }
    }

    public void Render(Action draw)
    {
        if (!_started || _disposed) return;
        _allocator.Reset();
        _cmdList.Reset(_allocator);
        draw?.Invoke();
        _cmdList.Close();
        _queue.ExecuteCommandLists(new ID3D12CommandList[] { _cmdList });

        _fenceValue++;
        _queue.Signal(_fence, _fenceValue);
        while (_fence.CompletedValue < _fenceValue)
            Thread.Sleep(1);
    }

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
                while (_fence.CompletedValue < _fenceValue)
                    Thread.Sleep(1);
            }
        }
        catch (Exception) { }

        _cmdList?.Dispose();
        _allocator?.Dispose();
        _queue?.Dispose();
        _fence?.Dispose();
        _device?.Dispose();
        _adapter?.Dispose();
        _factory?.Dispose();
        GC.SuppressFinalize(this);
    }

    ~Device() => Dispose();
}
