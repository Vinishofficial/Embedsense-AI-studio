# EmbedSense AI Studio

**Design a circuit, program a virtual Arduino Uno, and measure the result in one Windows desktop app.** EmbedSense connects the schematic, firmware editor, SPICE solver and AVR emulator. You can follow a change from an input pin through the sketch to a waveform, a serial message or a moving servo.

[**Download for Windows x64**](https://github.com/Vinishofficial/Embedsense-AI-studio/releases/download/v1.0.0/EmbedSense-AI-Studio-win-x64.zip) · [Guided experiments](docs/EXPERIMENTS.md) · [Build from source](#build-from-source) · [Architecture](#architecture)

![Full EmbedSense workspace with the hardware library, Arduino servo circuit, sketch editor, and live dual-channel oscilloscope](docs/workspace.png)

*The potentiometer is halfway up. CH2 reads 2.49 V, the sketch requests 89° on the LCD, and CH1 captures the 50 Hz servo signal. All three readings come from the same simulation.*

## Run your first project

1. Extract the **entire ZIP** and open `ElectroFlow.App.exe`. The unsigned package includes the .NET runtime, native AVR bridge and component artwork. Keep the DLLs and Assets folder beside the executable.
2. Choose **Load Bundled Demo → 03_Arduino_Servo_LCD_Scope**, then **Run**. Open **Firmware** on the right and **Virtual Oscilloscope** below the canvas.
3. Drag the potentiometer. Watch CH2 move, the width of the CH1 pulses change, and the LCD update. Switch to **Serial Monitor** to see each new angle.

No board, compiler installation or AI account is required for the bundled projects. The [experiment guide](docs/EXPERIMENTS.md) includes expected readings, a firmware edit and an overcurrent fault you can reproduce.

## Explore the application

| Task | Where to start |
| --- | --- |
| Build a circuit from scratch | [Schematic editor and hardware library](#schematic-editor-and-hardware-library) |
| Diagnose a voltage or current | [Simulation and measurements](#simulation-and-measurements) |
| Write and run a sketch | [Arduino firmware and serial I/O](#arduino-firmware-and-serial-io) |
| Inspect a package or add a part | [Component import and 3D inspection](#component-import-and-3d-inspection) |
| Ask about wiring, code or datasheets | [EmbedSense AI](#embedsense-ai) |
| Navigate the workbench | [Workspace controls](#workspace-controls) |

### Schematic editor and hardware library

Start with **New**, filter the hardware library, select a part and click the canvas to place it. The 15 bundled parts include a DC source and ground, resistor, capacitor, 2N2222 transistor, four LED colors, two switches, potentiometer, Uno R3, SG90 servo and 16×2 LCD.

- **Wire** routes right-angle connections on a 10 px grid. Use **Tab** to flip the bend. A wire ending on another segment creates a junction. Crossing two wire interiors leaves the nets separate.
- **Select** a component to change its designator and electrical parameters in **Inspector**. Rotate it, inspect its package or attach a 3D model.
- **Save** writes a JSON-based `.eflow` project with components, connections, probes and sketch data. Use **Open** to resume the project.

![Inspector showing R1 at 47 ohms with live voltage, current and power alongside net and component diagnostics](docs/inspector.png)

**Try a voltage divider.** Place a 5 V source, ground and two 1 kΩ resistors. Connect the resistors in series from the positive terminal to ground and connect the negative terminal to the same ground. Probe the midpoint and press **Run**. Expect about 2.5 V. Change the lower resistor to 2 kΩ and apply the parameters. The midpoint should rise to about 3.33 V.

### Simulation and measurements

The simulator uses SpiceSharp for DC operating points and transient analysis. Every 100 µs of simulated time corresponds to 1,600 CPU cycles at 16 MHz. Use **Pause → Step** to advance a single interval, cycle speed between 0.25× and 4×, or **Reset** to restart time and restore burned LEDs.

| Instrument | What it tells you |
| --- | --- |
| **Inspector** | Voltage, current, power or device state for the selected component |
| **Simulation Diagnostics** | Net voltages and component currents across the schematic |
| **Virtual Oscilloscope** | Up to four channels with volts/div, time/div, trigger level and edge, pulse frequency and duty cycle |
| **Serial Monitor** | Text the virtual UART sends and receives, with optional timestamps and auto-scroll |
| **Compiler Output** | Compiler backend and messages from the last build |
| **AI Activity** | Assistant activity during a task |

Select **Probe** and click a pin or wire. Use **Auto Scale** to find a trace and **Freeze** to inspect it. **Clear** removes samples while **Drop** detaches all probes.

### Arduino firmware and serial I/O

![Arduino Blink sketch beside the running Uno circuit and simulated UART output](docs/firmware.png)

Open **Firmware** to search and edit the sketch. **Compile & Load into Virtual Arduino** builds it and loads the result into the emulated ATmega328P. Use **Full Log** for diagnostics. You can also load compiled HEX or ELF firmware.

The native core models GPIO, timers, PWM, a 10-bit ADC and USART0. The simulator decodes HD44780 LCD writes and SG90 control pulses. In **Serial Monitor**, use **Send TX** to inject input into firmware that reads serial data.

**Try a timing change.** In demo 02, change both delays from 250 to 500 ms and recompile. The LED cycle changes from 2 Hz to 1 Hz. Check the serial messages against CH1 and CH2 to see which output is high.

### Component import and 3D inspection

![Component editor with editable pin definitions, a 2D schematic symbol and a rotatable package preview](docs/library.png)

1. Open **3D / Import Studio**. Choose **New Custom Part** or import a supported Proteus, SPICE, KiCad or `.efcomp` file.
2. Review pin names, labels, electrical kinds and footprint. Choose the simulation model independently of the artwork. Load an SVG to customize the schematic symbol.
3. Attach a STEP/STP, OBJ, STL or WRL/VRML model. Drag to orbit, scroll to zoom and toggle **Wireframe** to inspect the mesh.
4. Choose **Save & Place on Schematic** to use the part, or **Export .efcomp Package** to reuse its definition.

**Import limits.** A symbol or mesh alone does not implement device behavior. Check for the inspector’s symbol-only warning. Some STEP geometry is approximated for preview. Verify imported pin assignments against the part’s datasheet.

### EmbedSense AI

![AI panel showing operating modes and context controls beside the circuit and simulation diagnostics](docs/copilot.png)

Open **EmbedSense AI** and configure OpenAI, Anthropic, Gemini or an OpenAI-compatible endpoint. Choose a model and review which context switches are enabled before sending a request. Windows DPAPI protects saved API keys. Selected context can be sent to the configured provider.

| Mode | Example task |
| --- | --- |
| **Chat** | “Trace the path from A0 to the servo and explain why the LCD reads 89°.” |
| **Assisted** | “Propose a change that reverses the servo direction.” Review the proposed edits before applying them. |
| **Agent** | “Inspect the Blink sketch, change its frequency to 1 Hz, compile it and check the result.” Review action prompts and the activity log. |

Use **Import PDF / Text** to add a datasheet. The context switches cover sketch code, circuit structure, component properties, simulation and UART output, and document excerpts. Compiler log sharing has a separate setting. The screenshot shows the panel before provider setup.

### Workspace controls

Resize or collapse the library, right panel and console. Workspace settings include grid snapping, voltage colors, current flow, glow, component telemetry and reduced motion.

| Shortcut | Action |
| --- | --- |
| **Ctrl+K** | Search commands, parts and demos |
| **Space + drag** or **middle drag** | Pan the canvas |
| **R** / **Delete** | Rotate the selected part or remove the selection |
| **Tab** / **Esc** | Flip a wire bend or cancel the current operation |
| **Ctrl+Z** / **Ctrl+Y** | Undo or redo |
| **F11** | Toggle full screen |


## Build from source

Use Windows x64 with Git, the .NET 10 SDK, and Visual Studio 2026 or Build Tools with **Desktop development with C++**, MSVC x64 tools and a Windows SDK. Open PowerShell and run the following commands.

```powershell
git clone https://github.com/Vinishofficial/Embedsense-AI-studio.git
cd Embedsense-AI-studio
dotnet build ElectroFlow.slnx
dotnet run --project ElectroFlow.App --no-build
```

In Visual Studio, open `ElectroFlow.slnx`, select **ElectroFlow.App** as the startup project and press **F5**. The build compiles the native AVR bridge and copies it beside the app.

## Tests

After building, run the demo checks alone or the entire suite.

```powershell
dotnet test ElectroFlow.Tests --no-build --filter FullyQualifiedName~Phase4DemosAndScopeTests
dotnet test ElectroFlow.slnx --no-build
```

The [demo tests](ElectroFlow.Tests/Phase4DemosAndScopeTests.cs) check LED current and burnout, alternating outputs, serial messages, scope samples, LCD text and servo movement. Five additional import and saved-circuit tests skip when their external fixtures are absent. See [ImportedSymbolTests](ElectroFlow.Tests/ImportedSymbolTests.cs) and [Dht11Tests](ElectroFlow.Tests/Dht11Tests.cs) for the environment variables.

## Architecture

The source uses the internal solution name **ElectroFlow**.

| Project | Responsibility |
| --- | --- |
| [Core](ElectroFlow.Core/) | Schematic models, grid snapping, wire routing, net compilation and `.eflow` JSON persistence |
| [SimEngine](ElectroFlow.SimEngine/) | SpiceSharp analysis, 100 µs co-simulation steps, Arduino compilation, servo and LCD decoding |
| [NativeBridge](ElectroFlow.NativeBridge/) | C++20 AVR interpreter, GPIO, timers, ADC, USART and HEX/ELF loading |
| [App](ElectroFlow.App/) | Avalonia and SkiaSharp workspace, component library, sketch editor, instruments and optional AI assistant |
| [Tests](ElectroFlow.Tests/) | xUnit circuit, firmware, persistence, UI and architecture checks |

## Troubleshooting

- **Missing native DLL** — Check that MSVC x64 tools are installed. Run `dotnet build ElectroFlow.slnx --no-incremental` and check for `ElectroFlow.App/bin/Debug/net10.0/ElectroFlow.NativeBridge.dll`.
- **Sketch fails to compile** — Check **Compiler Output** for the selected backend and diagnostics. The built-in compiler supports a subset of Arduino syntax. For sketches that need external libraries, configure Arduino CLI with the Uno AVR core and the required libraries.
- **Empty instruments** — Load a bundled Arduino circuit, press **Run**, and verify that the channel probes are present. Move RV1 in demo 03 to generate another serial reading.
