---
name: build-and-verify
description: Builds ElectroFlow.slnx (including native C++ ElectroFlow.NativeBridge.dll), verifies strict architectural boundary rules, runs the xUnit test suite, and diagnoses/fixes build or test errors up to 5 iterations.
---

# Build and Verify ElectroFlow

Follow this exact procedure whenever validating changes to the ElectroFlow workspace:

## 1. Architecture Boundary Check
Verify zero forbidden cross-layer dependencies before building:
1. Inspect `ElectroFlow.Core/ElectroFlow.Core.csproj` and `ElectroFlow.Core/**/*.cs`:
   - Confirm NO references or `using` statements for `Avalonia`, `SkiaSharp`, `Svg.Skia`, or `SpiceSharp`.
2. Inspect `ElectroFlow.SimEngine/ElectroFlow.SimEngine.csproj` and `ElectroFlow.SimEngine/**/*.cs`:
   - Confirm NO references or `using` statements for `Avalonia`, `SkiaSharp`, or `Svg.Skia`.
3. Inspect `ElectroFlow.App` Skia render paths (`Render` / `OnPaintSurface`):
   - Confirm no `new SKPaint`, `new SKPath`, `new SKMaskFilter`, or `SKShader.Create*` calls inside the per-frame render path.

## 2. Build Solution & Native Bridge
Run from workspace root:
```powershell
dotnet build ElectroFlow.slnx --no-incremental
```
Confirm:
- Exit code is `0` with zero CS/MSB compiler errors.
- `ElectroFlow.NativeBridge.dll` is present in `ElectroFlow.App/bin/Debug/net10.0/` (or active configuration output directory).

## 3. Run Automated Test Suite
```powershell
dotnet test ElectroFlow.slnx --no-build
```
Confirm all tests in `ElectroFlow.Tests` pass with 0 failures and 0 skipped assertions.

## 4. Iterative Auto-Fix Loop (Max 5 Retries)
If boundary checks, native C++ compilation, `dotnet build`, or `dotnet test` fail:
1. Read the full compiler/test error output and locate the exact file and line.
2. Fix the root cause cleanly without relaxing assertions or bypassing architecture boundaries.
3. Re-run `dotnet build ElectroFlow.slnx` and `dotnet test ElectroFlow.slnx` (up to 5 consecutive iterations) until green.
