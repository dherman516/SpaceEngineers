using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace apidump;

class Program
{
    static IEnumerable<Type> GetLoadableTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null).Cast<Type>(); }
    }

    static void Main()
    {
        var asm = typeof(Vortice.Direct3D12.D3D12).Assembly;
        Console.WriteLine($"Assembly: {asm.FullName}");
        var types = GetLoadableTypes(asm).OrderBy(t => t.FullName).ToList();
        Console.WriteLine($"Total types: {types.Count}");
        foreach (var t in types)
            Console.WriteLine($"TYPE {t.FullName}  kind={t.BaseType?.Name ?? "-"}");

        foreach (var name in new[] { "Vortice.Direct3D12.CpuDescriptorHandle", "Vortice.Direct3D12.GpuDescriptorHandle", "Vortice.Direct3D12.VertexBufferView", "Vortice.Direct3D12.IndexBufferView", "Vortice.Direct3D12.RenderTargetViewDescription", "Vortice.Direct3D12.DepthStencilViewDescription", "Vortice.Direct3D12.ShaderResourceViewDescription", "Vortice.Direct3D12.ConstantBufferViewDescription", "Vortice.Direct3D12.UnorderedAccessViewDescription", "Vortice.Direct3D12.GraphicsPipelineStateDescription", "Vortice.Direct3D12.RootSignatureDescription", "Vortice.Direct3D12.RootSignatureVersion", "Vortice.Direct3D12.RootSignatureFlags", "Vortice.Direct3D12.RootParameter", "Vortice.Direct3D12.RootParameterType", "Vortice.Direct3D12.DescriptorRange", "Vortice.Direct3D12.DescriptorRangeType", "Vortice.Direct3D12.ShaderVisibility", "Vortice.Direct3D12.InputLayoutDescription", "Vortice.Direct3D12.InputElementDescription", "Vortice.Direct3D12.InputElementDescription__Native", "Vortice.Direct3D12.RasterizerDescription", "Vortice.Direct3D12.BlendDescription", "Vortice.Direct3D12.DepthStencilDescription", "Vortice.Direct3D12.ShaderBytecode", "Vortice.Direct3D12.HeapDescription", "Vortice.Direct3D12.QueryHeapDescription", "Vortice.Direct3D12.ResourceBarrierFlags", "Vortice.Direct3D12.ClearFlags", "Vortice.Direct3D12.CpuPageProperty", "Vortice.Direct3D12.MemoryPool", "Vortice.Direct3D12.DepthStencilValue", "Vortice.Direct3D12.TransitionBarrier", "Vortice.Direct3D12.ResourceTransitionBarrier", "Vortice.Direct3D12.PipelineStateFlags", "Vortice.Direct3D12.TextureAddressMode", "Vortice.Direct3D12.Filter", "Vortice.Direct3D12.ComparisonFunction" })
        {
            var t = types.FirstOrDefault(x => x.FullName == name);
            if (t == null) { Console.WriteLine($"\n=== {name} MISSING ==="); continue; }
            Console.WriteLine($"\n=== {name} ===");
            if (t.IsEnum)
            {
                foreach (var n in Enum.GetNames(t)) Console.WriteLine($"  enum {n} = {Convert.ToInt64(Enum.Parse(t, n))}");
            }
            else
            {
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(m => m.Name))
                {
                    var ps = string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"));
                    var ret = m.ReturnType.Name;
                    Console.WriteLine($"  {(m.IsStatic ? "static " : "")}{ret} {m.Name}({ps})");
                }
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(p => p.Name))
                    Console.WriteLine($"  PROP {p.PropertyType.Name} {p.Name} (canRead={p.CanRead} canWrite={p.CanWrite})");
                foreach (var c in t.GetConstructors(BindingFlags.Public | BindingFlags.Instance).OrderBy(c => c.Name))
                    Console.WriteLine($"  ctor({string.Join(", ", c.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})");
                var fields = t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                foreach (var f in fields) Console.WriteLine($"  FIELD {f.FieldType.Name} {f.Name}");
            }
        }

        // DXGI: swapchain / factory surface
        var dxgi = typeof(Vortice.DXGI.DXGI).Assembly;
        Console.WriteLine($"\n=== DXGI assembly: {dxgi.FullName} ===");
        var dtypes = GetLoadableTypes(dxgi).Where(t => t.Name.Contains("SwapChain") || t.Name.Contains("Factory") || t.Name.Contains("Adapter") || t.Name.Contains("DXGI"))
            .OrderBy(t => t.FullName).ToList();
        foreach (var t in dtypes)
        {
            Console.WriteLine($"\n-- {t.FullName} kind={(t.IsInterface ? "interface" : t.IsEnum ? "enum" : t.IsClass ? "class" : t.IsValueType ? "struct" : "?")} base={t.BaseType?.Name ?? "-"}");
            if (t.IsEnum) { foreach (var n in Enum.GetNames(t)) Console.WriteLine($"  enum {n} = {Convert.ToInt64(Enum.Parse(t, n))}"); continue; }
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(m => m.Name))
                Console.WriteLine($"  {(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})");
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(p => p.Name))
                Console.WriteLine($"  PROP {p.PropertyType.Name} {p.Name}");
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine($"  FIELD {f.FieldType.Name} {f.Name}");
        }


        // Referenced assemblies: find where FeatureLevel/PrimitiveTopology/ResourceStates/Format/RawRect live.
        {
            Console.WriteLine("\n=== REFERENCED ASSEMBLIES ===");
            var seed = new[] { typeof(Vortice.Direct3D12.D3D12), typeof(Vortice.DXGI.IDXGIFactory), typeof(Vortice.Mathematics.Viewport) };
            var seen = new HashSet<string>();
            var queue = new Queue<Assembly>();
            foreach (var t in seed) queue.Enqueue(t.Assembly);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (!seen.Add(cur.FullName)) continue;
                Console.WriteLine($"REF {cur.FullName}");
                foreach (var ra in cur.GetReferencedAssemblies())
                {
                    Console.WriteLine($"  -> {ra}");
                    try
                    {
                        var loaded = Assembly.Load(ra);
                        if (!seen.Contains(loaded.FullName)) queue.Enqueue(loaded);
                    }
                    catch (Exception ex) { Console.WriteLine($"  !! load failed: {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            foreach (var asmName in new[] { "Vortice", "Vortice.Direct3D12", "Vortice.DXGI", "Vortice.Mathematics", "SharpGen.Runtime" })
            {
                try
                {
                    var targetAsm = Assembly.Load(asmName);
                    Console.WriteLine($"=== TARGET ASSEMBLY {asmName} ({targetAsm.FullName}) ===");
                    foreach (var t in GetLoadableTypes(targetAsm))
                    {
                        if (t.Name.Contains("FeatureLevel") || t.Name.Contains("PrimitiveTopology") || t.Name.Contains("ResourceStates") || t.Name == "Format" || t.Name == "RawRect" || t.Name == "RawBool")
                        {
                            var kind = t.IsEnum ? "Enum" : t.IsInterface ? "Interface" : t.IsValueType ? "ValueType" : "class";
                            Console.WriteLine($"FOUND {t.FullName} kind={kind}");
                        }
                    }
                }
                catch (Exception ex) { Console.WriteLine($"=== TARGET ASSEMBLY {asmName} LOAD FAILED: {ex.GetType().Name}: {ex.Message} ==="); }
            }
        }

        // Shared SharpGen assemblies: Vortice root + Vortice.Mathematics + full DXGI type list.
        foreach (var asmName in new[] { "SharpGen.Runtime", "Vortice", "Vortice.Mathematics", "Vortice.DXGI", "Vortice.DirectX" })
        {
            Assembly shared;
            try { shared = Assembly.Load(asmName); }
            catch (Exception ex) { Console.WriteLine($"\\n=== Assembly {asmName} LOAD FAILED: {ex.GetType().Name}: {ex.Message} ===\\n"); continue; }
            Console.WriteLine($"\\n=== SHARED ASSEMBLY {shared.FullName} ===");
            var allTypes = GetLoadableTypes(shared).OrderBy(t => t.FullName).ToList();
            foreach (var t in allTypes)
                Console.WriteLine($"TYPE {t.FullName}  kind={(t.IsInterface ? "interface" : t.IsEnum ? "enum" : t.IsClass ? "class" : t.IsValueType ? "struct" : "?")} base={t.BaseType?.Name ?? "-"}");
            var interesting = new[] { "Viewport", "PrimitiveTopology", "FeatureLevel", "ResourceStates", "ResourceState", "Format", "Color4", "SizeI", "RawRect", "RectI", "Rational", "Usage", "SampleDescription", "SwapEffect", "AlphaMode", "Scaling", "PresentFlags", "BufferUsage", "ModeDescription", "ModeScanlineOrder", "ModeScaling", "FrameStatistics", "PresentParameters", "Luid", "RawBool", "AdapterDescription", "AdapterDescription1", "AdapterDescription2", "AdapterDescription3", "ModeRotation", "Matrix3x2", "HdrMetadataType", "HdrMetadataHdr10", "MultiplaneOverlayYCbCrFlags", "MemorySegmentGroup", "QueryVideoMemoryInfo", "GpuPreference", "WindowAssociationFlags", "Feature", "SwapChainFullscreenDescription", "ShaderBytecode", "InputElementDescription", "InputLayoutDescription", "GraphicsPipelineStateDescription", "RootSignatureDescription", "CommandQueueDescription", "DescriptorHeapDescription", "ResourceDescription", "HeapProperties", "ClearValue", "ResourceBarrier", "CpuDescriptorHandle", "GpuDescriptorHandle", "RenderTargetViewDescription", "VertexBufferView", "IndexBufferView", "DXGI", "D3D12" };
            foreach (var t in allTypes.Where(t => interesting.Contains(t.Name)))
            {
                Console.WriteLine($"\\n-- {t.FullName} kind={(t.IsInterface ? "interface" : t.IsEnum ? "enum" : t.IsClass ? "class" : t.IsValueType ? "struct" : "?")} base={t.BaseType?.Name ?? "-"}");
                if (t.IsEnum) { foreach (var n in Enum.GetNames(t)) Console.WriteLine($"  enum {n} = {Convert.ToInt64(Enum.Parse(t, n))}"); continue; }
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(m => m.Name))
                    Console.WriteLine($"  {(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})");
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(p => p.Name))
                    Console.WriteLine($"  PROP {p.PropertyType.Name} {p.Name} (canRead={p.CanRead} canWrite={p.CanWrite})");
                foreach (var c in t.GetConstructors(BindingFlags.Public | BindingFlags.Instance).OrderBy(c => c.Name))
                    Console.WriteLine($"  ctor({string.Join(", ", c.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})");
                foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    Console.WriteLine($"  FIELD {f.FieldType.Name} {f.Name}");
            }
        }

        // Detailed dump: ID3D12 interfaces (own + inherited members), structs, enums, Result.
        var detailedNames = new[]
        {
            "Vortice.Direct3D12.ID3D12Device", "Vortice.Direct3D12.ID3D12GraphicsCommandList",
            "Vortice.Direct3D12.ID3D12DescriptorHeap", "Vortice.Direct3D12.ID3D12Fence",
            "Vortice.Direct3D12.ID3D12CommandQueue", "Vortice.Direct3D12.ID3D12CommandAllocator",
            "Vortice.Direct3D12.ID3D12Resource", "Vortice.Direct3D12.ResourceStates",
            "Vortice.Direct3D12.ResourceFlags", "Vortice.Direct3D12.HeapProperties",
            "Vortice.Direct3D12.DescriptorHeapDescription", "Vortice.Direct3D12.CpuDescriptorHandle",
            "Vortice.Direct3D12.CommandQueueDescription", "Vortice.Direct3D12.ResourceDescription",
            "Vortice.Direct3D12.FenceFlags", "Vortice.Direct3D12.DescriptorHeapType",
            "Vortice.Direct3D12.DescriptorHeapFlags", "Vortice.Direct3D12.CommandListType",
            "Vortice.Direct3D12.ClearFlags", "Vortice.Direct3D12.ResourceBarrierFlags",
            "Vortice.Direct3D12.D3D12", "Vortice.Direct3D12.ID3D12CommandList",
            "Vortice.Direct3D12.ID3D12PipelineState", "Vortice.Direct3D12.TextureLayout",
            "Vortice.DXGI.IDXGISwapChain3", "Vortice.DXGI.IDXGISwapChain1", "Vortice.DXGI.IDXGISwapChain",
            "Vortice.DXGI.IDXGIFactory2", "Vortice.DXGI.DXGI", "Vortice.DXGI.SampleDescription",
            "Vortice.DXGI.SwapChainDescription1", "Vortice.DXGI.SwapChainFlags", "Vortice.DXGI.Format",
            "Vortice.DXGI.PresentFlags", "Vortice.DXGI.Scaling", "Vortice.DXGI.SwapEffect",
            "Vortice.DXGI.AlphaMode", "Vortice.Result", "SharpGen.Runtime.Result",
            "Vortice.Direct3D.FeatureLevel", "Vortice.Direct3D.PrimitiveTopology",
            "Vortice.Mathematics.Color4", "Vortice.Mathematics.Viewport", "Vortice.DCommon.AlphaMode",
        };
        var searchAsms = new List<Assembly>();
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            if (a.IsDynamic == false) searchAsms.Add(a);
        foreach (var n in new[] { "SharpGen.Runtime", "SharpGen.Runtime.COM", "Vortice", "Vortice.DirectX", "Vortice.Direct3D12", "Vortice.DXGI", "Vortice.Mathematics" })
        {
            try { var a = Assembly.Load(n); if (!searchAsms.Contains(a)) searchAsms.Add(a); }
            catch (Exception ex) { Console.WriteLine($"!! detailed-load {n} failed: {ex.GetType().Name}: {ex.Message}"); }
        }
        string Fmt(Type t)
        {
            if (t.IsGenericType)
                return t.Name.Split('`')[0] + "<" + string.Join(",", t.GetGenericArguments().Select(g => Fmt(g))) + ">";
            return t.Name;
        }
        foreach (var name in detailedNames)
        {
            Type found = null;
            foreach (var a in searchAsms)
            {
                try { found = GetLoadableTypes(a).FirstOrDefault(x => x.FullName == name); } catch { }
                if (found != null) break;
            }
            if (found == null) { Console.WriteLine($"\n=== DETAILED {name} MISSING ==="); continue; }
            Console.WriteLine($"\n=== DETAILED {found.FullName} kind={(found.IsInterface ? "interface" : found.IsEnum ? "enum" : found.IsValueType ? "struct" : found.IsClass ? "class" : "?")} base={found.BaseType?.Name ?? "-"} ===");
            if (found.IsEnum) { foreach (var n in Enum.GetNames(found)) Console.WriteLine($"  enum {n} = {Convert.ToInt64(Enum.Parse(found, n))}"); continue; }
            foreach (var m in found.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).OrderBy(m => m.Name).ThenBy(m => m.GetParameters().Length))
            {
                var gen = m.IsGenericMethod ? "<" + string.Join(",", m.GetGenericArguments().Select(g => Fmt(g))) + ">" : "";
                var ps = string.Join(", ", m.GetParameters().Select(p => (p.IsOut ? "out " : p.ParameterType.IsByRef ? "ref " : "") + Fmt(p.ParameterType) + " " + p.Name));
                Console.WriteLine($"  {(m.IsStatic ? "static " : "")}{Fmt(m.ReturnType)} {m.Name}{gen}({ps})");
            }
            foreach (var p in found.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).OrderBy(p => p.Name))
                Console.WriteLine($"  PROP {Fmt(p.PropertyType)} {p.Name} (canRead={p.CanRead} canWrite={p.CanWrite})");
            foreach (var c in found.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                Console.WriteLine($"  ctor({string.Join(", ", c.GetParameters().Select(p => Fmt(p.ParameterType) + " " + p.Name))})");
            foreach (var f in found.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                Console.WriteLine($"  FIELD {Fmt(f.FieldType)} {f.Name}");
        }

    }
}
