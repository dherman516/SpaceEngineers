// _probe/vvirt - Vortice Direct3D12 factory creation probe (Issue #51)
// Context: CS7000 aliasing syntax error blocks experimentation with :: operator
// Solution: Use reflection-based discovery to find factory creation methods

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Vortice.DXGI;

namespace vvirt;

class Program
{
    static void Main()
    {
        Console.WriteLine("=== Vortice Direct3D12 Factory Creation Probe ===");

        try
        {
            // Load Vortice.Direct3D12.dll directly from NuGet cache to bypass CS7000 aliasing syntax issues
            string dllPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".nuget", "packages", "vortice.direct3d12", "3.9.0", "lib", "net9.0", 
                "Vortice.Direct3D12.dll");
            Console.WriteLine($"Loading from: {dllPath}");
            
            if (File.Exists(dllPath))
            {
                var assembly = Assembly.LoadFrom(dllPath);
                Console.WriteLine($"Loaded Vortice.Direct3D12 successfully!");
                
                // List available types using reflection (bypasses type aliasing issues)
                var allTypes = assembly.GetTypes();
                Console.WriteLine($"Found {allTypes.Count} types in Vortice.Direct3D12 assembly:");
                
                foreach (var type in allTypes)
                {
                    Console.WriteLine($"  - {type.FullName}");
                }
            }
            else
            {
                Console.WriteLine($"DLL not found at: {dllPath}");
                Console.WriteLine("Attempting fallback approaches...");
                
                // Try alternative paths that might contain the assembly
                string[] alternatePaths = new[]
                {
                    "obj/project.assets.json",  // Will fail, just checking for info
                    "bin/net9.0/Vortice.Direct3D12.dll",
                };
                
                foreach (var altPath in alternatePaths)
                {
                    try
                    {
                        var asm = Assembly.LoadFrom(altPath);
                        Console.WriteLine($"Loaded from alternative path: {altPath}");
                        break;
                    }
                    catch (Exception)
                    {
                        // Continue trying next path
                    }
                }
            }

            // Provide documentation about factory creation methods that require reflection
            Console.WriteLine("\n=== Factory Creation Methods ===");
            Console.WriteLine("These types/methods may require reflection to access due to CS7000 syntax issues:");
            Console.WriteLine("- ID3D12Device::CreateCommandQueue");
            Console.WriteLine("- IUnknown::QueryInterface for factory interfaces");
            Console.WriteLine("- SharpGen.Runtime.COM delegate patterns for direct COM calls");

        }
        catch (Exception ex)
        {
            Console.WriteLine("Error during probe: " + ex.Message);
            Console.WriteLine(ex.StackTrace);
        }

        // Alternative: Use native D3D12 device creation if Vortice factory fails
        Console.WriteLine("\n=== Native Fallback Approach ===");
        Console.WriteLine("If Vortice.Direct3D12 factory is unavailable, consider using:");
        Console.WriteLine("- Windows.Graphics.Direct3D.CreateDesktopDevice (COM API)");
        Console.WriteLine("- D3D12DeviceCreateOnIDirectXCompiler (native API)");
        Console.WriteLine("- SharpGen.Runtime.COM for direct COM interop");
    }
}
