# ElectroFlow Architecture & Engineering Governance

## 1. Strict Modular Boundaries (`ElectroFlow.slnx`)
All code lives inside five strictly separated projects targeting `net10.0` (C# 14) and MSVC C++20:

1. **`ElectroFlow.Core`** (Class Library, `net10.0`)
   - **Owns:** Domain models (`SchematicDocument`, `ElectronicComponent`, `Pin`, `Wire`, `Net`, `Probe`, `Point2D`), 10px logical grid snapping, orthogonal wire routing with T-junction detection, Union-Find (`DisjointSet`) netlist compiler (`Net_0` strictly reserved for Ground), and `.eflow` JSON persistence.
   - **Forbidden:** ZERO `PackageReference` or `using` directives for `Avalonia`, `SkiaSharp`, `Svg.Skia`, `SpiceSharp`, or UI types.

2. **`ElectroFlow.SimEngine`** (Class Library, `net10.0`)
   - **Owns:** Translation from `ElectroFlow.Core` netlists to `SpiceSharp.Circuit` (`OP` + `Transient`), dedicated simulation thread publishing lock-free immutable `SimSnapshot` records, 100 µs MCU-SPICE co-simulation scheduler (1,600 cycles @ 16 MHz), HD44780 16x2 LCD and SG90 Servo decoders, `arduino-cli` + built-in AVR `.ino` compiler, and `[LibraryImport]` P/Invoke bindings to `ElectroFlow.NativeBridge.dll`.
   - **Forbidden:** ZERO `Avalonia`, `SkiaSharp`, or UI references.

3. **`ElectroFlow.NativeBridge`** (MSVC C++20 Dynamic-Link Library)
   - **Owns:** Cycle-stepping ATmega328P AVR core (`simavr` wrapper or self-contained C++20 AVR interpreter + GPIO/Timers/PWM/ADC/USART0 + `.hex`/`.elf` loaders) exposing `extern "C"` C ABI:
     `mcu_init`, `mcu_reset`, `mcu_step_cycles`, `mcu_read_port`, `mcu_write_pin`, `mcu_set_adc_voltage`, `mcu_uart_read`, `mcu_uart_write`, `mcu_dispose` (plus supplementary firmware & pin-event helpers).
   - **Build Integration:** Automatically builds `ElectroFlow.NativeBridge.dll` and copies it into `ElectroFlow.App` output directory during both `dotnet build` and Visual Studio 2026 builds.

4. **`ElectroFlow.App`** (Avalonia UI MVVM Desktop App, `net10.0`)
   - **Owns:** Dark engineering workspace UI (`CommunityToolkit.Mvvm`), GPU-accelerated 60 FPS `SkiaSharp` + `Svg.Skia` schematic canvas, realistic component artwork (`Assets/Components/`), Arduino Sketch Editor, Virtual Oscilloscope, Serial Monitor, and bundled demo schematics (`Assets/Demos/`).

5. **`ElectroFlow.Tests`** (xUnit Test Project, `net10.0`)
   - **Owns:** Unit and integration tests covering Union-Find net merging, Ohm's law, series/parallel dividers, diode $V_f$ & LED overcurrent (`> 40 mA`) burnout, MCU GPIO/PWM/UART simulation, compiled Blink integration, and `.eflow` JSON round-trip persistence.

---

## 2. Zero-Allocation 60 FPS SkiaSharp Rules
- **NEVER** allocate `new SKPaint()`, `new SKPath()`, `new SKMaskFilter()`, `new SKShader`, `new SKFont`, or `new SKTypeface()` inside `Render` / `OnPaintSurface`.
- Pre-allocate and pool all paints, paths, mask filters, radial bloom shaders, and typefaces inside `SkiaRenderResources` on canvas initialization and dispose them cleanly on teardown.
- Mutate existing pooled objects (`paint.Color`, `paint.StrokeWidth`, `path.Reset()`) during frame rendering; cache discrete `SKPathEffect.CreateDash(...)` phase buckets or pre-built dash effects to prevent per-frame native handle churn.

---

## 3. Component SVG & JSON Pin Manifest Conventions
- Every component type `<typeId>` has matching files in `ElectroFlow.App/Assets/Components/`:
  - `<typeId>.svg` — Realistic, crisp, high-contrast vector artwork with legible silkscreen labels (`viewBox` origin `(0, 0)` with integer `width` and `height` multiples of `10`).
  - `<typeId>.json` — Component metadata and pin manifest.
- **10px Logical Grid Alignment Rule:**
  - Every pin's `(LocalX, LocalY)` MUST be an exact multiple of `10` (`x % 10 == 0 && y % 10 == 0`).
  - Component rotation origin `(OriginX, OriginY)` (typically `(Width / 2, Height / 2)` rounded to a multiple of `10`, or `(0, 0)`) MUST be a multiple of `10` so rotating by `90°`, `180°`, or `270°` always preserves exact 10px grid alignment on every pin.
  - Component bounding width and height SHOULD be multiples of `20` when centered rotation is used so `Width / 2` and `Height / 2` are exact multiples of `10`.
