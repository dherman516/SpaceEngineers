// SE2SaveEditor.Gui - Direct3D 11 scene renderer (issue #43, part 2, PR 2).
//
// GPU twin of ViewerRenderer.Render: same scene conventions (scene space, orbit
// camera, 60-degree vertical FOV, near plane 0.5), same flat Lambert shading, so
// a frame rendered here matches the software rasterizer closely. Built entirely
// from system libraries (d3d11.dll + d3dcompiler_47.dll via hand-written COM
// interop) plus Core DTOs - no game assemblies, per the Gui rule.
//
// Design notes (see PR body for the full rationale):
//   * ONE HLSL source compiled to four entry points (VSMain / PSMesh / PSBox /
//     PSLine). DXBC bytes are cached between sessions under
//     %LOCALAPPDATA%\SE2SaveEditor\shader-cache (mirrors TextureCache from PR #50).
//   * PSMesh reproduces the software's 24-level quantized shading; PSBox uses the
//     continuous shade the software uses for box faces; PSLine is a flat stroke.
//   * Per-frame frustum culling against per-block bounding spheres (column-sum
//     planes from the row-vector viewProj), dynamic VB/IB via Map(WRITE_DISCARD),
//     one DrawIndexed per visible block. Mesh blocks replace their box (matches
//     the software's meshDrawn/skipIndices rule); box edges are an LINELIST pass
//     reusing the face vertex buffer with a LEQUAL depth state.
//   * Offscreen render target -> staging copy -> Map(READ) -> Bitmap. Interactive
//     use would want a swap chain; the stall is acceptable for one-shot renders.
//
// Public API mirrors ViewerRenderer.Render so ViewerForm and the screenshot
// harness can swap between the two. Ghost/player/link/nearby/origin overlays are
// NOT drawn here (software-only); noted as a PR 3 limitation.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using SE2SaveEditor.Core;

namespace SE2SaveEditor.Gui;

/// <summary>
/// Direct3D 11 renderer for the grid viewer. Falls back gracefully: if no D3D
/// device can be created (hardware or WARP), <see cref="Available"/> is false and
/// the caller keeps using <see cref="ViewerRenderer"/>.
/// </summary>
public sealed class GpuSceneRenderer : IDisposable
{
    // ----- DXGI formats (header-verified) -----
    private const int DXGI_FORMAT_R32G32B32_FLOAT = 6;
    private const int DXGI_FORMAT_D32_FLOAT = 40;
    private const int DXGI_FORMAT_R32_UINT = 42;
    private const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;

    // ----- D3D11 enums (header-verified) -----
    private const uint BIND_VERTEX = 0x1;
    private const uint BIND_INDEX = 0x2;
    private const uint BIND_CONSTANT = 0x4;
    private const uint BIND_RTV = 0x20;
    private const uint BIND_DSV = 0x40;
    private const uint USAGE_DEFAULT = 0;
    private const uint USAGE_DYNAMIC = 2;
    private const uint USAGE_STAGING = 3;
    private const uint CPU_WRITE = 0x10000;
    private const uint CPU_READ = 0x20000;
    private const int MAP_READ = 1;
    private const int MAP_WRITE_DISCARD = 4;
    private const int FILL_SOLID = 3;
    private const int CULL_NONE = 1;
    private const int COMP_LESS = 2;
    private const int COMP_LEQUAL = 4;
    private const int DEPTH_WRITE_ZERO = 0;
    private const int DEPTH_WRITE_ALL = 1;
    private const int STENCIL_KEEP = 1;
    private const int INPUT_PER_VERTEX = 0;
    private const int RTV_DIM_TEXTURE2D = 4;
    private const int DSV_DIM_TEXTURE2D = 3;
    private const uint CLEAR_DEPTH = 0x1;
    private const uint CLEAR_STENCIL = 0x2;
    private const int TOPO_LINELIST = 2;
    private const int TOPO_TRIANGLELIST = 4;
    private const int DRIVER_HARDWARE = 1;
    private const int DRIVER_WARP = 5;
    private const int FEATURE_LEVEL_11_0 = 0xb000;

    // ----- palette (mirrors ViewerRenderer constants) -----
    private static readonly Color BgColor = Color.FromArgb(13, 17, 23);
    private static readonly Color GridBase = Color.FromArgb(74, 144, 217);
    private static readonly Color GridStroke = Color.FromArgb(230, 120, 180);
    private static readonly Color MeshBase = Color.FromArgb(150, 168, 190);

    // Box face corner table - replicate ViewerRenderer.FaceCorners (private there).
    // Corner bit k: k&1 -> x hi/lo, k&2 -> y, k&4 -> z.
    private static readonly int[][] FaceCorners =
    {
        new[] { 0, 2, 4, 6 }, // -X
        new[] { 1, 3, 5, 7 }, // +X
        new[] { 0, 1, 4, 5 }, // -Y
        new[] { 2, 3, 6, 7 }, // +Y
        new[] { 0, 1, 2, 3 }, // -Z
        new[] { 4, 5, 6, 7 }, // +Z
    };

    // 12 box edges as vertex-index pairs (mirrors ViewerRenderer.BoxEdgePairs),
    // flattened for one LINELIST index buffer.
    private static readonly uint[] EdgeIndices =
    {
        0, 1, 2, 3, 4, 5, 6, 7,   // x-edges
        0, 2, 1, 3, 4, 6, 5, 7,   // y-edges
        0, 4, 1, 5, 2, 6, 3, 7,   // z-edges
    };

    // ----- structs (Sequential layouts verified against the SDK headers) -----

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public int Format;
        public uint SampleDescCount;
        public uint SampleDescQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_DEPTH_STENCIL_DESC
    {
        [MarshalAs(UnmanagedType.Bool)] public bool DepthEnable;
        public uint DepthWriteMask;
        public int DepthFunc;
        [MarshalAs(UnmanagedType.Bool)] public bool StencilEnable;
        public byte StencilReadMask;
        public byte StencilWriteMask;
        public int FrontStencilFailOp;
        public int FrontStencilZFailOp;
        public int FrontStencilPassOp;
        public int FrontDepthFunc;
        public int BackStencilFailOp;
        public int BackStencilZFailOp;
        public int BackStencilPassOp;
        public int BackDepthFunc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_RASTERIZER_DESC
    {
        public int FillMode;
        public int CullMode;
        [MarshalAs(UnmanagedType.Bool)] public bool FrontCounterClockwise;
        public int DepthBias;
        public float DepthBiasClamp;
        public float SlopeScaledDepthBias;
        [MarshalAs(UnmanagedType.Bool)] public bool DepthClipEnable;
        [MarshalAs(UnmanagedType.Bool)] public bool ScissorEnable;
        [MarshalAs(UnmanagedType.Bool)] public bool MultisampleEnable;
        [MarshalAs(UnmanagedType.Bool)] public bool AntialiasedLineEnable;
    }

    // Blittable INPUT_ELEMENT_DESC: SemanticName is a permanently-pinned ANSI
    // "POSITION\0" (GCHandle pinning of an LPStr field does NOT marshal the string).
    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_INPUT_ELEMENT_DESC_PTR
    {
        public IntPtr SemanticName;
        public uint SemanticIndex;
        public int Format;
        public uint InputSlot;
        public uint AlignedByteOffset;
        public int InputSlotClass;
        public uint InstanceDataStepRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIEWPORT
    {
        public float TopLeftX;
        public float TopLeftY;
        public float Width;
        public float Height;
        public float MinDepth;
        public float MaxDepth;
    }

    // ----- COM interfaces (vtable slots verified against dxsdk headers) -----

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("8ba5fb08-5195-40e2-ac58-0d989c3a0102")]
    private interface ID3D10Blob
    {
        [PreserveSig] IntPtr GetBufferPointer(); // slot 3
        [PreserveSig] nint GetBufferSize();      // slot 4
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("dc8e63f3-d12b-4952-b47b-5e45026a862d")]
    private interface ID3D11Resource { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("48570b85-d1ee-4fcd-a250-eb350722b037")]
    private interface ID3D11Buffer { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("6f15aaf2-d208-4e89-9a4b-489535d34f9c")]
    private interface ID3D11Texture2D { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("dfdba067-0b8d-4865-875b-d7b4516cc164")]
    private interface ID3D11RenderTargetView { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("9fdac92a-1876-48c3-afad-25b94f84a9b6")]
    private interface ID3D11DepthStencilView { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("3b301d64-d678-4289-8897-22f8928b72f3")]
    private interface ID3D11VertexShader { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("ea82e40d-51dc-4f33-93d4-db7c9125ae8c")]
    private interface ID3D11PixelShader { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("e4819ddc-4cf0-4025-bd26-5de82a3e07b7")]
    private interface ID3D11InputLayout { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("9bb4ab81-ab1a-4d8f-b506-fc04200b6ee7")]
    private interface ID3D11RasterizerState { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("03823efb-8d8f-4e1c-9aa2-f64bb2cbfdf1")]
    private interface ID3D11DepthStencilState { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("db6f6ddb-ac77-4e88-8253-819df9bbf140")]
    private interface ID3D11Device
    {
        // IUnknown occupies slots 0-2; Create* begin at slot 3. Placeholders keep
        // unused slots aligned (COM interop does not offset inherited vtables).
        void CreateBuffer(ref D3D11_BUFFER_DESC pDesc, IntPtr pInitialData, out ID3D11Buffer ppBuffer);                 // 3
        void P04();                                                                                                    // 4  CreateTexture1D
        void CreateTexture2D(ref D3D11_TEXTURE2D_DESC pDesc, IntPtr pInitialData, out ID3D11Texture2D ppTexture2D);      // 5
        void P06();                                                                                                    // 6  CreateTexture3D
        void P07();                                                                                                    // 7  CreateSRV
        void P08();                                                                                                    // 8  CreateUAV
        void CreateRenderTargetView(ID3D11Resource pResource, IntPtr pDesc, out ID3D11RenderTargetView ppRenderTargetView); // 9
        void CreateDepthStencilView(ID3D11Resource pResource, IntPtr pDesc, out ID3D11DepthStencilView ppDepthStencilView); // 10
        void CreateInputLayout(IntPtr pElementDescs, uint NumElements, IntPtr pBytecode, nint BytecodeLength, out ID3D11InputLayout ppLayout); // 11
        void CreateVertexShader(IntPtr pBytecode, nint BytecodeLength, IntPtr pClassLinkage, out ID3D11VertexShader ppVS); // 12
        void P13();                                                                                                    // 13 CreateGS
        void P14();                                                                                                    // 14 CreateGSWithStreamOutput
        void CreatePixelShader(IntPtr pBytecode, nint BytecodeLength, IntPtr pClassLinkage, out ID3D11PixelShader ppPS); // 15
        void P16();                                                                                                    // 16 CreateHS
        void P17();                                                                                                    // 17 CreateDS
        void P18();                                                                                                    // 18 CreateCS
        void P19();                                                                                                    // 19 CreateClassLinkage
        void P20();                                                                                                    // 20 CreateBlendState
        void CreateDepthStencilState(ref D3D11_DEPTH_STENCIL_DESC pDesc, out ID3D11DepthStencilState ppState);          // 21
        void CreateRasterizerState(ref D3D11_RASTERIZER_DESC pDesc, out ID3D11RasterizerState ppState);                 // 22
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("c0bfa96c-e089-44fb-8eaf-26f8796190da")]
    private interface ID3D11DeviceContext
    {
        // ID3D11DeviceChild contributes slots 3-6; context methods start at 7.
        void P03();                                                                                                    // 3  GetDevice
        void P04();                                                                                                    // 4  GetPrivateData
        void P05();                                                                                                    // 5  SetPrivateData
        void P06();                                                                                                    // 6  SetPrivateDataInterface
        void VSSetConstantBuffers(uint StartSlot, uint NumBuffers, ref ID3D11Buffer pBuffers);                         // 7
        void P08();                                                                                                    // 8  PSSetShaderResources
        void PSSetShader(ID3D11PixelShader pShader, IntPtr pClassInstances, uint NumClassInstances);                   // 9
        void P10();                                                                                                    // 10 PSSetSamplers
        void VSSetShader(ID3D11VertexShader pShader, IntPtr pClassInstances, uint NumClassInstances);                  // 11
        void DrawIndexed(uint IndexCount, int StartIndexLocation, int BaseVertexLocation);                            // 12
        void P13();                                                                                                    // 13 Draw
        void Map(ID3D11Resource pResource, uint Subresource, int MapType, uint MapFlags, out D3D11_MAPPED_SUBRESOURCE pMapped); // 14
        void Unmap(ID3D11Resource pResource, uint Subresource);                                                       // 15
        void PSSetConstantBuffers(uint StartSlot, uint NumBuffers, ref ID3D11Buffer pBuffers);                         // 16
        void IASetInputLayout(ID3D11InputLayout pLayout);                                                             // 17
        void IASetVertexBuffers(uint StartSlot, uint NumBuffers, ref ID3D11Buffer pBuffers, ref uint pStrides, IntPtr pOffsets); // 18
        void IASetIndexBuffer(ID3D11Buffer pBuffer, int Format, uint Offset);                                         // 19
        void P20();                                                                                                    // 20 DrawIndexedInstanced
        void P21();                                                                                                    // 21 DrawInstanced
        void P22();                                                                                                    // 22 GSSetConstantBuffers
        void P23();                                                                                                    // 23 GSSetShader
        void IASetPrimitiveTopology(int Topology);                                                                    // 24
        void P25();                                                                                                    // 25 VSSetShaderResources
        void P26();                                                                                                    // 26 VSSetSamplers
        void P27();                                                                                                    // 27 Begin
        void P28();                                                                                                    // 28 End
        void P29();                                                                                                    // 29 GetData
        void P30();                                                                                                    // 30 SetPredication
        void P31();                                                                                                    // 31 GSSetShaderResources
        void P32();                                                                                                    // 32 GSSetSamplers
        void OMSetRenderTargets(uint NumRTVs, ref ID3D11RenderTargetView ppRTVs, ID3D11DepthStencilView pDSV);         // 33
        void P34();                                                                                                    // 34 OMSetRenderTargetsAndUAV
        void P35();                                                                                                    // 35 OMSetBlendState
        void OMSetDepthStencilState(ID3D11DepthStencilState pState, uint StencilRef);                                 // 36
        void P37();                                                                                                    // 37 SOSetTargets
        void P38();                                                                                                    // 38 DrawAuto
        void P39();                                                                                                    // 39 DrawIndexedInstancedIndirect
        void P40();                                                                                                    // 40 DrawInstancedIndirect
        void P41();                                                                                                    // 41 Dispatch
        void P42();                                                                                                    // 42 DispatchIndirect
        void RSSetState(ID3D11RasterizerState pState);                                                                // 43
        void RSSetViewports(uint NumViewports, ref D3D11_VIEWPORT pViewports);                                        // 44
        void P45();                                                                                                    // 45 RSSetScissorRects
        void P46();                                                                                                    // 46 CopySubresourceRegion
        void CopyResource(ID3D11Resource pDst, ID3D11Resource pSrc);                                                  // 47
        void P48();                                                                                                    // 48 UpdateSubresource
        void P49();                                                                                                    // 49 CopyStructureCount
        void ClearRenderTargetView(ID3D11RenderTargetView pRTV, IntPtr pColor);                                       // 50
        void P51();                                                                                                    // 51 ClearUAVUint
        void P52();                                                                                                    // 52 ClearUAVFloat
        void ClearDepthStencilView(ID3D11DepthStencilView pDSV, uint ClearFlags, float Depth, byte Stencil);          // 53
    }

    // ----- P/Invoke -----

    [DllImport("d3d11.dll", EntryPoint = "D3D11CreateDevice")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int DriverType,
        IntPtr pSoftware,
        int Flags,
        int[] pFeatureLevels,
        int FeatureLevels,
        int SDKVersion,
        out ID3D11Device ppDevice,
        out int pFeatureLevel,
        out ID3D11DeviceContext ppImmediateContext);

    [DllImport("d3dcompiler_47.dll", EntryPoint = "D3DCompile", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nint SrcDataSize,
        string pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        string pEntrypoint,
        string pTarget,
        uint Flags1,
        uint Flags2,
        out ID3D10Blob ppCode,
        out ID3D10Blob ppErrorMsgs);

    // ----- HLSL: one source, four entry points -----

    private const string ShaderSource =
        "cbuffer ViewBuffer : register(b0)\n" +
        "{\n" +
        "    float4x4 gViewProj;\n" +
        "    float4 gEye;\n" +
        "};\n" +
        "cbuffer BaseColor : register(b1)\n" +
        "{\n" +
        "    float4 gBase;\n" +
        "};\n" +
        "\n" +
        "struct VSIn  { float3 pos : POSITION; };\n" +
        "struct VSOut { float4 svpos : SV_POSITION; float3 scenePos : SCENEPOS; };\n" +
        "\n" +
        "VSOut VSMain(VSIn input)\n" +
        "{\n" +
        "    VSOut o;\n" +
        "    o.svpos = mul(float4(input.pos, 1.0), gViewProj);\n" +
        "    o.scenePos = input.pos;\n" +
        "    return o;\n" +
        "}\n" +
        "\n" +
        "float3 FaceNormal(float3 scenePos)\n" +
        "{\n" +
        "    float3 c = cross(ddx(scenePos), ddy(scenePos));\n" +
        "    float cl = dot(c, c);\n" +
        "    float3 n = (cl > 1e-24) ? c * rsqrt(cl) : float3(0.0, 1.0, 0.0);\n" +
        "    float3 toEye = gEye.xyz - scenePos;\n" +
        "    if (dot(n, toEye) < 0.0) n = -n;\n" +
        "    return n;\n" +
        "}\n" +
        "\n" +
        "float4 PSMesh(VSOut input) : SV_Target\n" +
        "{\n" +
        "    float3 n = FaceNormal(input.scenePos);\n" +
        "    float3 light = normalize(float3(-0.35, 0.8, -0.49));\n" +
        "    float nl = max(0.0, dot(n, light));\n" +
        "    float level = clamp(round(nl * 23.0), 0.0, 23.0);\n" +
        "    float shade = 0.42 + 0.58 * (level / 23.0);\n" +
        "    return float4(gBase.xyz * shade, 1.0);\n" +
        "}\n" +
        "\n" +
        "float4 PSBox(VSOut input) : SV_Target\n" +
        "{\n" +
        "    float3 n = FaceNormal(input.scenePos);\n" +
        "    float3 light = normalize(float3(-0.35, 0.8, -0.49));\n" +
        "    float nl = max(0.0, dot(n, light));\n" +
        "    float shade = 0.42 + 0.58 * nl;\n" +
        "    return float4(gBase.xyz * shade, 1.0);\n" +
        "}\n" +
        "\n" +
        "float4 PSLine(VSOut input) : SV_Target\n" +
        "{\n" +
        "    return float4(gBase.xyz, 1.0);\n" +
        "}\n";

    // ----- state -----

    public bool Available { get; private set; }
    public string Status { get; private set; } = "not initialized";

    private ID3D11Device _device;
    private ID3D11DeviceContext _ctx;
    private int _driverType;

    private ID3D11InputLayout _layout;
    private ID3D11VertexShader _vs;
    private ID3D11PixelShader _psMesh;
    private ID3D11PixelShader _psBox;
    private ID3D11PixelShader _psLine;
    private ID3D11RasterizerState _rastSolid;
    private ID3D11DepthStencilState _depthLess;
    private ID3D11DepthStencilState _depthLequal;

    private ID3D11Buffer _cbView;   // b0: viewProj (16 floats) + eye (4 floats) = 80 bytes
    private ID3D11Buffer _cbMesh;   // b1: MeshBase
    private ID3D11Buffer _cbBox;    // b1: GridBase
    private ID3D11Buffer _cbEdge;   // b1: GridStroke
    private ID3D11Buffer _vb;       // dynamic vertex buffer
    private ID3D11Buffer _ib;       // dynamic index buffer
    private ID3D11Buffer _edgeIb;   // static 24-uint LINELIST index buffer

    private ID3D11Texture2D _rt;
    private ID3D11Texture2D _dsvTex;
    private ID3D11Texture2D _staging;
    private ID3D11RenderTargetView _rtv;
    private ID3D11DepthStencilView _dsv;
    private int _targetW, _targetH;

    // fill scratch (growable)
    private float[] _vbData = new float[0];
    private uint[] _ibData = new uint[0];
    private byte[] _vbScratch = new byte[0];
    private byte[] _ibScratch = new byte[0];
    private int _vbCount, _ibCount;
    private readonly List<DrawItem> _meshDraws = new List<DrawItem>(2048);
    private readonly List<DrawItem> _boxDraws = new List<DrawItem>(2048);

    // scene cache (single entry, keyed by ViewerScene reference)
    private ViewerScene _cachedScene;
    private SceneGpu _sceneGpu;

    // pinned helpers
    private readonly byte[] _semanticPos = new byte[] { (byte)'P', (byte)'O', (byte)'S', (byte)'I', (byte)'T', (byte)'I', (byte)'O', (byte)'N', 0 };
    private readonly float[] _bgColor = new float[] { BgColor.R / 255f, BgColor.G / 255f, BgColor.B / 255f, 1f };
    private readonly float[] _cb0Floats = new float[20];
    private readonly byte[] _cb0Scratch = new byte[80];
    private D3D11_INPUT_ELEMENT_DESC_PTR _inputElem = new D3D11_INPUT_ELEMENT_DESC_PTR();
    private GCHandle _semanticPosHandle, _bgColorHandle, _inputElemHandle;
    private readonly List<GCHandle> _pinnedBytecode = new List<GCHandle>(4);

    private float[] _planes = new float[24]; // 6 frustum planes x 4

    private struct DrawItem
    {
        public int VertOffset;
        public int IdxOffset;
        public int IdxCount;
    }

    private sealed class SceneGpu
    {
        public int BlockCount;
        public WorldPos[] Centers;
        public double[] Radii;
        public MeshBlockPlacement[] MeshByBlock;
    }

    public GpuSceneRenderer()
    {
        try
        {
            if (!TryCreateDevice(out string reason))
            {
                Available = false;
                Status = reason;
                return;
            }
            CreateStaticBuffers();
            CreateStates();
            CreateShaders();
            Available = true;
            Status = _driverType == DRIVER_HARDWARE ? "hardware" : "WARP";
        }
        catch (Exception ex)
        {
            Available = false;
            Status = "init failed: " + ex.Message;
        }
    }

    private bool TryCreateDevice(out string reason)
    {
        int[] featureLevels = new int[] { FEATURE_LEVEL_11_0 };
        int hrHw = D3D11CreateDevice(IntPtr.Zero, DRIVER_HARDWARE, IntPtr.Zero, 0, featureLevels, 1, 0,
            out _device, out int fl, out _ctx);
        if (hrHw == 0)
        {
            _driverType = DRIVER_HARDWARE;
            reason = null;
            return true;
        }
        int hrWarp = D3D11CreateDevice(IntPtr.Zero, DRIVER_WARP, IntPtr.Zero, 0, featureLevels, 1, 0,
            out _device, out fl, out _ctx);
        if (hrWarp == 0)
        {
            _driverType = DRIVER_WARP;
            reason = null;
            return true;
        }
        reason = $"D3D11CreateDevice failed (hardware 0x{hrHw:X8}, WARP 0x{hrWarp:X8})";
        return false;
    }

    private void CreateStates()
    {
        var rast = new D3D11_RASTERIZER_DESC
        {
            FillMode = FILL_SOLID,
            CullMode = CULL_NONE,
            FrontCounterClockwise = false,
            DepthBias = 0,
            DepthBiasClamp = 0f,
            SlopeScaledDepthBias = 0f,
            DepthClipEnable = true,
            ScissorEnable = false,
            MultisampleEnable = false,
            AntialiasedLineEnable = false,
        };
        _device.CreateRasterizerState(ref rast, out _rastSolid);

        var depthFaces = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = true,
            DepthWriteMask = DEPTH_WRITE_ALL,
            DepthFunc = COMP_LESS,
            StencilEnable = false,
            StencilReadMask = 0xff,
            StencilWriteMask = 0xff,
            FrontStencilFailOp = STENCIL_KEEP,
            FrontStencilZFailOp = STENCIL_KEEP,
            FrontStencilPassOp = STENCIL_KEEP,
            FrontDepthFunc = COMP_LESS,
            BackStencilFailOp = STENCIL_KEEP,
            BackStencilZFailOp = STENCIL_KEEP,
            BackStencilPassOp = STENCIL_KEEP,
            BackDepthFunc = COMP_LESS,
        };
        _device.CreateDepthStencilState(ref depthFaces, out _depthLess);

        var depthEdges = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = true,
            DepthWriteMask = DEPTH_WRITE_ZERO,
            DepthFunc = COMP_LEQUAL,
            StencilEnable = false,
            StencilReadMask = 0xff,
            StencilWriteMask = 0xff,
            FrontStencilFailOp = STENCIL_KEEP,
            FrontStencilZFailOp = STENCIL_KEEP,
            FrontStencilPassOp = STENCIL_KEEP,
            FrontDepthFunc = COMP_LEQUAL,
            BackStencilFailOp = STENCIL_KEEP,
            BackStencilZFailOp = STENCIL_KEEP,
            BackStencilPassOp = STENCIL_KEEP,
            BackDepthFunc = COMP_LEQUAL,
        };
        _device.CreateDepthStencilState(ref depthEdges, out _depthLequal);
    }

    private void CreateStaticBuffers()
    {
        _cbView = CreateBuffer(80, BIND_CONSTANT, CPU_WRITE);
        _cbMesh = CreateBufferWithInit(16, BIND_CONSTANT, ColorToFloats(MeshBase));
        _cbBox = CreateBufferWithInit(16, BIND_CONSTANT, ColorToFloats(GridBase));
        _cbEdge = CreateBufferWithInit(16, BIND_CONSTANT, ColorToFloats(GridStroke));

        var vbDesc = new D3D11_BUFFER_DESC { ByteWidth = 0, Usage = USAGE_DYNAMIC, BindFlags = BIND_VERTEX, CPUAccessFlags = CPU_WRITE };
        // placeholder zero-width buffer is invalid; create lazily on first use instead.
        // We create a small initial buffer and grow it as needed.
        vbDesc.ByteWidth = 65536 * 4;
        _device.CreateBuffer(ref vbDesc, IntPtr.Zero, out _vb);
        _vbData = new float[65536];
        _vbScratch = new byte[65536 * 4];

        var ibDesc = new D3D11_BUFFER_DESC { ByteWidth = 0, Usage = USAGE_DYNAMIC, BindFlags = BIND_INDEX, CPUAccessFlags = CPU_WRITE };
        ibDesc.ByteWidth = 65536 * 4;
        _device.CreateBuffer(ref ibDesc, IntPtr.Zero, out _ib);
        _ibData = new uint[65536];
        _ibScratch = new byte[65536 * 4];

        // static edge index buffer (24 uints), filled once via initial data.
        byte[] edgeBytes = new byte[EdgeIndices.Length * 4];
        Buffer.BlockCopy(EdgeIndices, 0, edgeBytes, 0, edgeBytes.Length);
        var edgeDesc = new D3D11_BUFFER_DESC { ByteWidth = (uint)edgeBytes.Length, Usage = USAGE_DYNAMIC, BindFlags = BIND_INDEX, CPUAccessFlags = CPU_WRITE };
        GCHandle h = GCHandle.Alloc(edgeBytes, GCHandleType.Pinned);
        try { _device.CreateBuffer(ref edgeDesc, h.AddrOfPinnedObject(), out _edgeIb); }
        finally { h.Free(); }
    }

    private ID3D11Buffer CreateBuffer(uint bytes, uint bind, uint cpu)
    {
        var desc = new D3D11_BUFFER_DESC { ByteWidth = bytes, Usage = USAGE_DYNAMIC, BindFlags = bind, CPUAccessFlags = cpu };
        _device.CreateBuffer(ref desc, IntPtr.Zero, out ID3D11Buffer b);
        return b;
    }

    private ID3D11Buffer CreateBufferWithInit(uint bytes, uint bind, float[] data)
    {
        byte[] b = new byte[bytes];
        Buffer.BlockCopy(data, 0, b, 0, (int)bytes);
        var desc = new D3D11_BUFFER_DESC { ByteWidth = bytes, Usage = USAGE_DYNAMIC, BindFlags = bind, CPUAccessFlags = CPU_WRITE };
        GCHandle h = GCHandle.Alloc(b, GCHandleType.Pinned);
        ID3D11Buffer buf = null;
        try { _device.CreateBuffer(ref desc, h.AddrOfPinnedObject(), out buf); }
        finally { h.Free(); }
        return buf;
    }

    private static float[] ColorToFloats(Color c) => new[] { c.R / 255f, c.G / 255f, c.B / 255f, 1f };

    private void CreateShaders()
    {
        byte[] vs = CompileOrLoadCached("VSMain", "vs_5_0");
        byte[] mesh = CompileOrLoadCached("PSMesh", "ps_5_0");
        byte[] box = CompileOrLoadCached("PSBox", "ps_5_0");
        byte[] line = CompileOrLoadCached("PSLine", "ps_5_0");

        _semanticPosHandle = GCHandle.Alloc(_semanticPos, GCHandleType.Pinned);
        _bgColorHandle = GCHandle.Alloc(_bgColor, GCHandleType.Pinned);
        _inputElem.SemanticName = _semanticPosHandle.AddrOfPinnedObject();
        _inputElem.SemanticIndex = 0;
        _inputElem.Format = DXGI_FORMAT_R32G32B32_FLOAT;
        _inputElem.InputSlot = 0;
        _inputElem.AlignedByteOffset = 0;
        _inputElem.InputSlotClass = INPUT_PER_VERTEX;
        _inputElem.InstanceDataStepRate = 0;
        // pin AFTER filling: GCHandle.Alloc on a struct boxes it, so the pinned
        // copy must already hold the final field values.
        _inputElemHandle = GCHandle.Alloc(_inputElem, GCHandleType.Pinned);

        GCHandle vh = GCHandle.Alloc(vs, GCHandleType.Pinned);
        _pinnedBytecode.Add(vh);
        _device.CreateInputLayout(_inputElemHandle.AddrOfPinnedObject(), 1, vh.AddrOfPinnedObject(), (nint)vs.Length, out _layout);

        _device.CreateVertexShader(vh.AddrOfPinnedObject(), (nint)vs.Length, IntPtr.Zero, out _vs);
        _device.CreatePixelShader(PinAndTrack(mesh), (nint)mesh.Length, IntPtr.Zero, out _psMesh);
        _device.CreatePixelShader(PinAndTrack(box), (nint)box.Length, IntPtr.Zero, out _psBox);
        _device.CreatePixelShader(PinAndTrack(line), (nint)line.Length, IntPtr.Zero, out _psLine);
    }

    private IntPtr PinAndTrack(byte[] b)
    {
        GCHandle h = GCHandle.Alloc(b, GCHandleType.Pinned);
        _pinnedBytecode.Add(h);
        return h.AddrOfPinnedObject();
    }

    private static string ShaderCacheDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SE2SaveEditor", "shader-cache");

    private static string Sha256Short(string s)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
        var sb = new StringBuilder(32);
        for (int i = 0; i < 16; i++) sb.Append(h[i].ToString("x2"));
        return sb.ToString();
    }

    private byte[] CompileOrLoadCached(string entry, string target)
    {
        string dir = ShaderCacheDir;
        Directory.CreateDirectory(dir);
        string hash = Sha256Short(ShaderSource + "\n" + entry + "\n" + target);
        string path = Path.Combine(dir, $"{entry}_{target}_{hash}.dxbc");
        if (File.Exists(path))
        {
            try
            {
                byte[] cached = File.ReadAllBytes(path);
                if (cached.Length > 4) return cached;
            }
            catch { /* fall through to recompile */ }
        }
        byte[] dxbc = CompileShader(entry, target);
        try { File.WriteAllBytes(path, dxbc); } catch { /* cache is best-effort */ }
        return dxbc;
    }

    private byte[] CompileShader(string entry, string target)
    {
        byte[] src = Encoding.ASCII.GetBytes(ShaderSource);
        int hr = D3DCompile(src, (nint)src.Length, "scene.hlsl", IntPtr.Zero, IntPtr.Zero, entry, target, 0, 0,
            out ID3D10Blob code, out ID3D10Blob errors);
        if (hr != 0)
        {
            string msg = "unknown error";
            if (errors != null)
            {
                try
                {
                    IntPtr p = errors.GetBufferPointer();
                    if (p != IntPtr.Zero) msg = Marshal.PtrToStringAnsi(p);
                }
                catch { /* keep default message */ }
            }
            throw new InvalidOperationException($"shader compile {entry}/{target} failed (0x{hr:X8}): {msg}");
        }
        nint len = code.GetBufferSize();
        IntPtr ptr = code.GetBufferPointer();
        byte[] dxbc = new byte[(int)len];
        Marshal.Copy(ptr, dxbc, 0, (int)len);
        return dxbc;
    }

    // ----- scene cache -----

    private void EnsureSceneGpu(ViewerScene scene)
    {
        if (_cachedScene == scene && _sceneGpu != null) return;
        _sceneGpu = BuildSceneGpu(scene);
        _cachedScene = scene;
    }

    private static SceneGpu BuildSceneGpu(ViewerScene s)
    {
        int n = s.BlockCorners.Count;
        var g = new SceneGpu { BlockCount = n, Centers = new WorldPos[n], Radii = new double[n] };
        for (int i = 0; i < n; i++)
        {
            var corners = s.BlockCorners[i];
            double cx = 0, cy = 0, cz = 0;
            for (int k = 0; k < 8; k++) { cx += corners[k * 3]; cy += corners[k * 3 + 1]; cz += corners[k * 3 + 2]; }
            cx /= 8; cy /= 8; cz /= 8;
            g.Centers[i] = new WorldPos(cx, cy, cz);
            double r2 = 0;
            for (int k = 0; k < 8; k++)
            {
                double dx = corners[k * 3] - cx, dy = corners[k * 3 + 1] - cy, dz = corners[k * 3 + 2] - cz;
                double d2 = dx * dx + dy * dy + dz * dz;
                if (d2 > r2) r2 = d2;
            }
            g.Radii[i] = Math.Sqrt(r2);
        }
        g.MeshByBlock = new MeshBlockPlacement[n];
        foreach (var mb in s.MeshBlocks)
        {
            if (mb.BlockIndex >= 0 && mb.BlockIndex < n) g.MeshByBlock[mb.BlockIndex] = mb;
        }
        return g;
    }

    // ----- render -----

    public Bitmap Render(ViewerScene scene, ViewerCamera cam, ViewerToggles toggles, int width, int height)
    {
        if (!Available) throw new InvalidOperationException("GPU renderer unavailable: " + Status);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));

        EnsureSceneGpu(scene);
        EnsureTargets(width, height);

        var (right, up, fwd, eye) = ViewerRenderer.CameraBasis(cam);
        double[] view = BuildView(right, up, fwd, eye);
        double aspect = (double)width / height;
        double fy = 1.0 / Math.Tan(Math.PI / 6.0);
        double fx = fy / aspect;
        double zn = 0.5;
        double zf = Math.Max(1000.0, cam.Dist + scene.GridSpan * 4.0);
        double[] proj = BuildProj(fx, fy, zn, zf);
        float[] vp = Mat4MulF(view, proj);
        ComputeFrustumPlanes(vp);

        for (int i = 0; i < 16; i++) _cb0Floats[i] = vp[i];
        _cb0Floats[16] = (float)eye.X;
        _cb0Floats[17] = (float)eye.Y;
        _cb0Floats[18] = (float)eye.Z;
        _cb0Floats[19] = 1f;

        bool showMeshes = toggles.ShowGrid && toggles.ShowBlockModels;
        bool showBoxes = toggles.ShowGrid;

        _meshDraws.Clear();
        _boxDraws.Clear();
        _vbCount = 0;
        _ibCount = 0;

        if (showMeshes || showBoxes)
        {
            var g = _sceneGpu;
            for (int i = 0; i < g.BlockCount; i++)
            {
                if (!SphereInFrustum(g.Centers[i], g.Radii[i])) continue;
                MeshBlockPlacement mb = showMeshes ? g.MeshByBlock[i] : null;
                if (mb != null && mb.Model != null && mb.Model.Lods.Count > 0)
                {
                    FillMesh(i, mb, eye);
                }
                else if (showBoxes)
                {
                    FillBox(i, scene, eye);
                }
            }
        }

        // clear
        _ctx.OMSetRenderTargets(1, ref _rtv, _dsv);
        _ctx.RSSetState(_rastSolid);
        _ctx.OMSetDepthStencilState(_depthLess, 0);
        var viewport = new D3D11_VIEWPORT { TopLeftX = 0, TopLeftY = 0, Width = (float)width, Height = (float)height, MinDepth = 0f, MaxDepth = 1f };
        _ctx.RSSetViewports(1, ref viewport);
        _ctx.ClearRenderTargetView(_rtv, _bgColorHandle.AddrOfPinnedObject());
        _ctx.ClearDepthStencilView(_dsv, CLEAR_DEPTH | CLEAR_STENCIL, 1.0f, 0);

        if (_vbCount > 0)
        {
            UploadConstantBuffer(_cbView, _cb0Floats, 20);
            UploadDynamic(_vb, _vbData, _vbCount, _vbScratch, _vbCount * 4);
            UploadDynamic(_ib, _ibData, _ibCount, _ibScratch, _ibCount * 4);

            uint stride = 12;
            _ctx.IASetInputLayout(_layout);
            _ctx.IASetVertexBuffers(0, 1, ref _vb, ref stride, IntPtr.Zero);
            _ctx.IASetIndexBuffer(_ib, DXGI_FORMAT_R32_UINT, 0);
            _ctx.IASetPrimitiveTopology(TOPO_TRIANGLELIST);
            _ctx.VSSetShader(_vs, IntPtr.Zero, 0);
            _ctx.VSSetConstantBuffers(0, 1, ref _cbView);
            _ctx.PSSetConstantBuffers(0, 1, ref _cbView);

            // mesh pass
            if (_meshDraws.Count > 0)
            {
                _ctx.PSSetShader(_psMesh, IntPtr.Zero, 0);
                _ctx.PSSetConstantBuffers(1, 1, ref _cbMesh);
                foreach (var d in _meshDraws) _ctx.DrawIndexed((uint)d.IdxCount, d.IdxOffset, d.VertOffset);
            }
            // box pass
            if (_boxDraws.Count > 0)
            {
                _ctx.PSSetShader(_psBox, IntPtr.Zero, 0);
                _ctx.PSSetConstantBuffers(1, 1, ref _cbBox);
                foreach (var d in _boxDraws)
                {
                    if (d.IdxCount > 0) _ctx.DrawIndexed((uint)d.IdxCount, d.IdxOffset, d.VertOffset);
                }
            }
            // edge pass (reuse face VB, static edge IB, LEQUAL depth, no depth write)
            if (_boxDraws.Count > 0)
            {
                _ctx.IASetIndexBuffer(_edgeIb, DXGI_FORMAT_R32_UINT, 0);
                _ctx.IASetPrimitiveTopology(TOPO_LINELIST);
                _ctx.PSSetShader(_psLine, IntPtr.Zero, 0);
                _ctx.PSSetConstantBuffers(1, 1, ref _cbEdge);
                _ctx.OMSetDepthStencilState(_depthLequal, 0);
                foreach (var d in _boxDraws)
                {
                    if (d.IdxCount == 0) continue; // fully backface-culled box: no faces, no stroke
                    _ctx.DrawIndexed(24, 0, d.VertOffset);
                }
            }
        }

        return Readback(width, height);
    }

    private static double[] BuildView(WorldPos right, WorldPos up, WorldPos fwd, WorldPos eye)
    {
        double[] m = new double[16];
        m[0] = right.X; m[1] = right.Y; m[2] = right.Z; m[3] = 0;
        m[4] = up.X; m[5] = up.Y; m[6] = up.Z; m[7] = 0;
        m[8] = fwd.X; m[9] = fwd.Y; m[10] = fwd.Z; m[11] = 0;
        m[12] = -(eye.X * right.X + eye.Y * right.Y + eye.Z * right.Z);
        m[13] = -(eye.X * up.X + eye.Y * up.Y + eye.Z * up.Z);
        m[14] = -(eye.X * fwd.X + eye.Y * fwd.Y + eye.Z * fwd.Z);
        m[15] = 1;
        return m;
    }

    private static double[] BuildProj(double fx, double fy, double zn, double zf)
    {
        double[] m = new double[16];
        m[0] = fx;
        m[5] = fy;
        m[10] = zf / (zf - zn);
        m[11] = 1;
        m[14] = -zn * zf / (zf - zn);
        return m;
    }

    private static float[] Mat4MulF(double[] a, double[] b)
    {
        var r = new float[16];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
                r[i * 4 + j] = (float)(a[i * 4] * b[j] + a[i * 4 + 1] * b[4 + j] + a[i * 4 + 2] * b[8 + j] + a[i * 4 + 3] * b[12 + j]);
        return r;
    }

    private void ComputeFrustumPlanes(float[] vp)
    {
        // columns of the row-major VP: col_j = (vp[j], vp[4+j], vp[8+j], vp[12+j])
        // clip = p * VP (row-vector), so plane coefficients come from COLUMN sums.
        SetPlane(0, vp, 0, vp, 3, +1); // left   = col0 + col3
        SetPlane(1, vp, 3, vp, 0, -1); // right  = col3 - col0
        SetPlane(2, vp, 1, vp, 3, +1); // bottom = col1 + col3
        SetPlane(3, vp, 3, vp, 1, -1); // top    = col3 - col1
        SetPlane(4, vp, 2, vp, 3, +1); // near   = col2 + col3
        SetPlane(5, vp, 3, vp, 2, -1); // far    = col3 - col2
    }

    private void SetPlane(int idx, float[] vp, int ia, float[] vb, int ib, int sign)
    {
        // column ia component k is vp[4k + ia]; column ib component k is vp[4k + ib].
        float ax = vp[ia] + sign * vp[ib];
        float ay = vp[4 + ia] + sign * vp[4 + ib];
        float az = vp[8 + ia] + sign * vp[8 + ib];
        float ad = vp[12 + ia] + sign * vp[12 + ib];
        float len = (float)Math.Sqrt(ax * ax + ay * ay + az * az);
        if (len < 1e-12f) len = 1f;
        _planes[idx * 4 + 0] = ax / len;
        _planes[idx * 4 + 1] = ay / len;
        _planes[idx * 4 + 2] = az / len;
        _planes[idx * 4 + 3] = ad / len;
    }

    private bool SphereInFrustum(WorldPos c, double r)
    {
        for (int p = 0; p < 6; p++)
        {
            double d = _planes[p * 4] * c.X + _planes[p * 4 + 1] * c.Y + _planes[p * 4 + 2] * c.Z + _planes[p * 4 + 3];
            if (d < -r) return false;
        }
        return true;
    }

    private void FillMesh(int blockIndex, MeshBlockPlacement mb, WorldPos eye)
    {
        double dx = eye.X - mb.CenterScene.X, dy = eye.Y - mb.CenterScene.Y, dz = eye.Z - mb.CenterScene.Z;
        double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        int lod = SelectLod(dist, mb.Model);
        BlockModelMesh mesh = mb.Model.Lods[lod];
        double[] M = mb.Matrix;
        WorldPos c = mb.CenterScene;
        int vcount = mesh.Positions.Length / 3;
        EnsureVbCapacity(_vbCount + vcount * 3);
        int vertOffset = _vbCount;
        for (int v = 0; v < vcount; v++)
        {
            double vx = mesh.Positions[v * 3], vy = mesh.Positions[v * 3 + 1], vz = mesh.Positions[v * 3 + 2];
            _vbData[_vbCount + v * 3] = (float)(M[0] * vx + M[1] * vy + M[2] * vz + c.X);
            _vbData[_vbCount + v * 3 + 1] = (float)(M[3] * vx + M[4] * vy + M[5] * vz + c.Y);
            _vbData[_vbCount + v * 3 + 2] = (float)(M[6] * vx + M[7] * vy + M[8] * vz + c.Z);
        }
        _vbCount += vcount * 3;
        int idxCount = mesh.Indices.Length;
        EnsureIbCapacity(_ibCount + idxCount);
        int idxOffset = _ibCount;
        for (int t = 0; t < idxCount; t++) _ibData[_ibCount + t] = (uint)mesh.Indices[t];
        _ibCount += idxCount;
        _meshDraws.Add(new DrawItem { VertOffset = vertOffset, IdxOffset = idxOffset, IdxCount = idxCount });
    }

    private static int SelectLod(double dist, BlockModel model)
    {
        int lod = dist >= 20 ? 3 : dist >= 10 ? 2 : dist >= 5 ? 1 : 0;
        return Math.Min(lod, model.Lods.Count - 1);
    }

    private void FillBox(int blockIndex, ViewerScene scene, WorldPos eye)
    {
        var corners = scene.BlockCorners[blockIndex];
        var center = scene.BlockCenters[blockIndex];
        EnsureVbCapacity(_vbCount + 24);
        int vertOffset = _vbCount;
        for (int k = 0; k < 24; k++) _vbData[_vbCount + k] = (float)corners[k];
        _vbCount += 24;

        int idxOffset = _ibCount;
        int idxCount = 0;
        for (int fi = 0; fi < 6; fi++)
        {
            var n = scene.FaceNormals[fi];
            double dot = n[0] * (eye.X - center.X) + n[1] * (eye.Y - center.Y) + n[2] * (eye.Z - center.Z);
            if (dot <= 0) continue; // backface (mirrors software AddFaces cull)
            EnsureIbCapacity(_ibCount + 6);
            var fc = FaceCorners[fi];
            _ibData[_ibCount] = (uint)fc[0];
            _ibData[_ibCount + 1] = (uint)fc[1];
            _ibData[_ibCount + 2] = (uint)fc[2];
            _ibData[_ibCount + 3] = (uint)fc[0];
            _ibData[_ibCount + 4] = (uint)fc[2];
            _ibData[_ibCount + 5] = (uint)fc[3];
            _ibCount += 6;
            idxCount += 6;
        }
        _boxDraws.Add(new DrawItem { VertOffset = vertOffset, IdxOffset = idxOffset, IdxCount = idxCount });
    }

    private void EnsureVbCapacity(int floats)
    {
        if (_vbData.Length >= floats) return;
        int newLen = _vbData.Length == 0 ? floats : Math.Max(floats, _vbData.Length * 2);
        Array.Resize(ref _vbData, newLen);
        Array.Resize(ref _vbScratch, newLen * 4);
        var desc = new D3D11_BUFFER_DESC { ByteWidth = (uint)(newLen * 4), Usage = USAGE_DYNAMIC, BindFlags = BIND_VERTEX, CPUAccessFlags = CPU_WRITE };
        _device.CreateBuffer(ref desc, IntPtr.Zero, out _vb);
    }

    private void EnsureIbCapacity(int count)
    {
        if (_ibData.Length >= count) return;
        int newLen = _ibData.Length == 0 ? count : Math.Max(count, _ibData.Length * 2);
        Array.Resize(ref _ibData, newLen);
        Array.Resize(ref _ibScratch, newLen * 4);
        var desc = new D3D11_BUFFER_DESC { ByteWidth = (uint)(newLen * 4), Usage = USAGE_DYNAMIC, BindFlags = BIND_INDEX, CPUAccessFlags = CPU_WRITE };
        _device.CreateBuffer(ref desc, IntPtr.Zero, out _ib);
    }

    private void EnsureTargets(int width, int height)
    {
        if (_rt != null && _targetW == width && _targetH == height) return;
        _rt = null; _dsvTex = null; _staging = null; _rtv = null; _dsv = null;

        var rtDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM, SampleDescCount = 1, SampleDescQuality = 0,
            Usage = USAGE_DEFAULT, BindFlags = BIND_RTV, CPUAccessFlags = 0, MiscFlags = 0,
        };
        _device.CreateTexture2D(ref rtDesc, IntPtr.Zero, out _rt);
        _device.CreateRenderTargetView((ID3D11Resource)(object)_rt, IntPtr.Zero, out _rtv);

        var dsvDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT_D32_FLOAT, SampleDescCount = 1, SampleDescQuality = 0,
            Usage = USAGE_DEFAULT, BindFlags = BIND_DSV, CPUAccessFlags = 0, MiscFlags = 0,
        };
        _device.CreateTexture2D(ref dsvDesc, IntPtr.Zero, out _dsvTex);
        _device.CreateDepthStencilView((ID3D11Resource)(object)_dsvTex, IntPtr.Zero, out _dsv);

        var stDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM, SampleDescCount = 1, SampleDescQuality = 0,
            Usage = USAGE_STAGING, BindFlags = 0, CPUAccessFlags = CPU_READ, MiscFlags = 0,
        };
        _device.CreateTexture2D(ref stDesc, IntPtr.Zero, out _staging);
        _targetW = width;
        _targetH = height;
    }

    private void UploadConstantBuffer(ID3D11Buffer cb, float[] data, int floats)
    {
        int bytes = floats * 4;
        _ctx.Map((ID3D11Resource)(object)cb, 0, MAP_WRITE_DISCARD, 0, out D3D11_MAPPED_SUBRESOURCE mapped);
        Buffer.BlockCopy(data, 0, _cb0Scratch, 0, bytes);
        Marshal.Copy(_cb0Scratch, 0, mapped.pData, bytes);
        _ctx.Unmap((ID3D11Resource)(object)cb, 0);
    }

    private void UploadDynamic(ID3D11Buffer buf, Array data, int count, byte[] scratch, int bytes)
    {
        _ctx.Map((ID3D11Resource)(object)buf, 0, MAP_WRITE_DISCARD, 0, out D3D11_MAPPED_SUBRESOURCE mapped);
        Buffer.BlockCopy(data, 0, scratch, 0, bytes);
        Marshal.Copy(scratch, 0, mapped.pData, bytes);
        _ctx.Unmap((ID3D11Resource)(object)buf, 0);
    }

    private Bitmap Readback(int width, int height)
    {
        _ctx.CopyResource((ID3D11Resource)(object)_staging, (ID3D11Resource)(object)_rt);
        _ctx.Map((ID3D11Resource)(object)_staging, 0, MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE mapped);

        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var bd = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        byte[] row = new byte[width * 4];
        for (int y = 0; y < height; y++)
        {
            IntPtr src = IntPtr.Add(mapped.pData, (int)((long)y * mapped.RowPitch));
            Marshal.Copy(src, row, 0, width * 4);
            Marshal.Copy(row, 0, IntPtr.Add(bd.Scan0, y * bd.Stride), width * 4);
        }
        bmp.UnlockBits(bd);
        _ctx.Unmap((ID3D11Resource)(object)_staging, 0);
        return bmp;
    }

    public void Dispose()
    {
        foreach (var h in _pinnedBytecode) if (h.IsAllocated) h.Free();
        _pinnedBytecode.Clear();
        if (_semanticPosHandle.IsAllocated) _semanticPosHandle.Free();
        if (_bgColorHandle.IsAllocated) _bgColorHandle.Free();
        if (_inputElemHandle.IsAllocated) _inputElemHandle.Free();
        _device = null;
        _ctx = null;
    }
}