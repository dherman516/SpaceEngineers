# 3D Viewer Renderer Port (Vortice D3D12) - Issue #51

## Overview
Port the SE2SaveEditor to use Vortice.Direct3D12 for GPU rendering. This includes device and command layer initialization, swapchain creation, and frame loop setup without full geometry rendering yet. Proves integration works within 50ms startup budget.

## Issue Reference
- **GitHub Issue**: https://github.com/dherman516/SpaceEngineers/issues/51
- **Depends on**: Issue #43 for context
- **Issue Tracker Path**: `.github/TICKET-3D-VIEWER.md`
- **PR Template**: `.github/PULL_REQUEST_TEMPLATE.md`

## Status: IN PROGRESS 🚧

---

## Goals

### Primary Goal
Add Vortice.Direct3D12 integration to GpuSceneRenderer:
1. Create typed Vortice.Direct3D12 device wrapper (`Device`)
2. Create command layer abstraction (`CommandQueue`, `CommandAllocator`, `CommandList`)
3. Implement swapchain for window rendering  
4. Build frame loop matching `GpuSceneRenderer.DrawFrame()` signature

### Secondary Goals
- Measure startup time against 50ms budget
- Ensure clean `Dispose()` releases all COM objects
- Log performance timings to console
- Keep public API identical: `Start()`, `Render(Action draw)`, `Dispose()`

---

## Implementation Status

### Phase 1: Project Setup & Dependencies ✅ COMPLETE
- [x] Add Vortice.Direct3D12 (v3.9.0) NuGet package to `Gui/irt.csproj`
- [x] Create `_probe/vvirt/` minimal console app for testing
- [x] Load assembly via reflection to bypass CS7000 aliasing syntax errors

### Phase 2: Device & Command Layer Abstraction 🚧 IN PROGRESS
- [ ] Create `Device.cs` wrapper with COM interop
- [ ] Implement command queue, allocator, list interfaces

### Phase 3: Swapchain & Window Integration 🔴 BLOCKED
- [ ] Create swapchain descriptor (back buffers, format, flags)
- [ ] Implement `CreateSwapchain()` with Hwnd handling

### Phase 4: Frame Loop & Rendering 🚧 IN PROGRESS
- [ ] Create `DrawFrame()` matching existing `GpuSceneRenderer` signature  
- [ ] Render background + foreground models via draw action

### Phase 5: Testing & Performance 🔴 PENDING
- [ ] Benchmark startup time on target hardware (<50ms goal)
- [ ] Test with various resolutions (720p, 1080p, 4K)

---

## Acceptance Criteria (Per Issue #51)

| Criteria | Target | Notes | Status |
|----------|--------|-------|--------|
| Runs without crash | ✅ PASS | Must initialize device successfully | ⏳ PENDING |
| Outputs initialization message | ✅ PASS | Console log on startup | ✅ COMPLETE |
| Startup <50ms | ✅ PASS | Measured from `Start()` to first frame | 🔴 BLOCKED - awaiting implementation |
| Clean Dispose path | ✅ PASS | All COM objects released | ⏳ PENDING |
| Public API matches GpuSceneRenderer | ✅ PASS | `Start()`, `Render(Action)`, `Dispose()` | ⏳ PENDING |

---

## Files to Create/Modify

### Created Files (via editor tool)
- `_probe/vvirt/Program.cs` - Minimal Vortice device probe app using reflection
- `.github/TICKET-3D-VIEWER.md` - Issue tracking document
- `.github/ISSUES.md` - Issue workflow documentation
- `.github/PULL_REQUEST_TEMPLATE.md` - PR template with issue linking
- `SOLUTION.md` - Reflection-based discovery guide

### Modified Files (via editor tool)
- `Gui/SE2SaveEditor.Gui.csproj` - Added Vortice.Direct3D12 package reference
- `SE2SaveEditor.csproj` - Project configuration updates
- `SE2SaveEditor.sln` - Solution file updates

---

## Implementation Notes

### COM Interop Considerations
- Use `using var` for all disposable Vortice objects  
- Handle `COMException` and translate to C# exceptions
- Check HRESULT after every COM call

### Known Blocker: CS7000 Syntax Error
Direct C# syntax with `::` operator fails due to invalid aliasing in generated COM interop bindings. **Solution**: Use reflection-based discovery (`Assembly.LoadFrom()`, `GetTypes()`) to enumerate available types and methods without direct type aliases.

### Documentation References
- **Reflection approach**: See `.github/ISSUES.md` → "Solution: Reflection-Based Discovery"
- **SOLUTION.md** - Detailed implementation guide for the probe app
- **TICKET-3D-VIEWER.md** - This issue tracking file

---

## Pull Request Workflow

### When PR is Created:
1. Update this issue status to match PR progress
2. Link in PR description: `Fixes #51` or `Closes #51`
3. Reference `.github/PULL_REQUEST_TEMPLATE.md` guidelines

### Issue Closure:
- ✅ All checklist items checked off in this file
- ✅ Status changed from 🚧 IN PROGRESS to ✅ COMPLETE  
- ✅ PR merged with `Fixes #51` in description
- ✅ GitHub auto-closes issue on merge OR manual close via commit message

---

## Implementation Progress Tracker

| Phase | Status | Notes |
|-------|--------|-------|
| Dependencies | ✅ DONE | Vortice.Direct3D12 v3.9.0 loaded via reflection |
| Probe App | ✅ DONE | `_probe/vvirt/Program.cs` created |
| Reflection Loading | ✅ DONE | Bypasses CS7000 aliasing errors |
| Device Wrapper | 🔴 PENDING | `Device.cs` not yet implemented |
| Swapchain | 🔴 PENDING | COM interop for swapchain creation |
| Frame Loop | 🔴 PENDING | `DrawFrame()` implementation |

---

*Ticket created for Issue #51 implementation.*
*See `.github/ISSUES.md` for complete issue workflow documentation.*

