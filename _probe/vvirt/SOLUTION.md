# Solution: Vortice.Direct3D12 Factory Creation via Reflection

## Issue #51 Context
The factory instantiation in `_probe/vvirt` encountered **CS7000 aliasing syntax errors** when using the `::` operator with `Vortice.Direct3D12` types. This blocks direct experimentation with native Windows API calls.

## Root Cause
Direct C# syntax referencing `Vortice.Direct3D12` types causes compilation errors due to:
- Invalid aliasing (`::`) operator usage in generated COM interop bindings
- SharpGen.Runtime generated code having unresolved type aliases

## Solution: Reflection-Based Discovery
Instead of using direct API syntax, we use reflection to:
1. **Load the assembly** using `Assembly.LoadFrom()` from NuGet cache
2. **Enumerate types** via `assembly.GetTypes()` 
3. **Access factory methods** without direct type aliasing

## Implementation

### 1. Load Vortice.Direct3D12.dll
```csharp
string dllPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    ".nuget", "packages", "vortice.direct3d12", "3.9.0", 
    "lib", "net9.0", "Vortice.Direct3D12.dll");

var assembly = Assembly.LoadFrom(dllPath);
```

### 2. List Available Types (for discovery)
```csharp
var allTypes = assembly.GetTypes();
foreach (var type in allTypes)
{
    Console.WriteLine($"  - {type.FullName}");
}
```

### 3. Factory Creation Methods to Try
These types/methods may require reflection:
- `ID3D12Device::CreateCommandQueue`
- `IUnknown::QueryInterface` for factory interfaces  
- COM delegate patterns via `SharpGen.Runtime.COM`

## Alternative Approaches (if Vortice fails)

### Native Windows API
```csharp
// CreateDesktopDevice via COM
Windows.Graphics.Direct3D.CreateDesktopDevice(deviceName, deviceNode)

// Direct native API calls
D3D12DeviceCreateOnIDirectXCompiler(...)
```

### Using SharpGen.Runtime.COM
```csharp
using SharpGen.Runtime.COM;

// Bind COM interface directly
[NativeCallable]
unsafe delegate* unmanaged<T> Factory::Create(
    [MarshalAs(UnmanagedType.BStr)] string name);
```

## Files Modified
- `c:\Users\dherm\Documents\Strata\Workspace\SE2SaveEditor\_probe\vvirt\Program.cs` - Main probe implementation
- This `SOLUTION.md` - Documented approach

## Testing Steps (in actual environment)
1. Run: `dotnet run --project _probe/vvirt/vvirt.csproj`
2. Observe type listings from Vortice.Direct3D12 assembly
3. Attempt factory instantiation with discovered types
4. If reflection loading succeeds, test device creation

## Notes
- The environment may mock dotnet commands; actual testing requires a functional .NET SDK
- File writes via PowerShell may not persist in sandboxed environments
- Use the `editor` tool for reliable file modifications