# EmbedSense AI Studio

Build a circuit, run an Arduino sketch, and compare the firmware’s serial output with voltages on a virtual oscilloscope. EmbedSense is a Windows desktop application that combines a SPICE circuit solver with an emulated ATmega328P. The three examples below run without a physical board or an AI account.

![Arduino Uno driving an SG90 servo and a 16×2 LCD showing 89 degrees with the potentiometer at 50%](docs/demo-03.png)

*Demo 03 at the midpoint. The LCD shows the angle requested by the sketch. The label under the servo shows its simulated position as it moves.*

[Quick start](#quick-start) · [Guided demonstration](#guided-demonstration) · [Tests](#tests) · [Architecture](#architecture)

## Quick start

Use Windows x64 with Git, the .NET 10 SDK, and Visual Studio 2026 or Build Tools with **Desktop development with C++**, MSVC x64 tools and a Windows SDK. Open PowerShell and run the following commands.

```powershell
git clone https://github.com/Vinishofficial/Embedsense-AI-studio.git
cd Embedsense-AI-studio
dotnet build ElectroFlow.slnx
dotnet run --project ElectroFlow.App --no-build
```

In Visual Studio, open `ElectroFlow.slnx`, select **ElectroFlow.App** as the startup project and press **F5**. The build compiles the native AVR bridge and copies it beside the app.

## Guided demonstration

Choose **Load Bundled Demo...** in the toolbar, select the numbered circuit and press **Run**. Pause before switching examples. The pictures here come from the simulator’s schematic renderer. Each [bundled schematic](ElectroFlow.App/Assets/Demos/) contains its wiring, component values and probes. The two Arduino examples also contain their sketches.

### 01 · How much current can the LED take?

![5 V source, closed switch, potentiometer, 47 ohm resistor and illuminated red LED](docs/demo-01.png)

Open [Interactive LED and burnout](ElectroFlow.App/Assets/Demos/01_LED_Interactive_And_Burnout.eflow). Toggle **SW1** off and back on, then drag the **RV1** dial. In this circuit, turning the dial up reduces the resistance in series with the LED.

| RV1 setting | What to watch for |
| --- | --- |
| 50% | The red LED glows at roughly 4–8 mA. |
| 85% | The LED brightens as current rises. |
| 98% | Current crosses the simulator’s 40 mA threshold and triggers a burnout fault. |

Return RV1 to 50% and press **Reset** to clear the fault. The threshold belongs to this simulation model.

### 02 · Match an Arduino sketch to its waveforms

![Arduino Uno with D13 high, the red LED lit, and separate CH1 and CH2 probes](docs/demo-02.png)

1. Run [Arduino Uno Blink](ElectroFlow.App/Assets/Demos/02_Arduino_Uno_Blink.eflow). D13 drives the red LED and D12 drives the green LED through separate 220 Ω resistors.
2. Open **Serial Monitor**. Look for `Arduino Uno Blink Started`, then alternating `D13=HIGH  D12=LOW` and `D13=LOW   D12=HIGH` messages.
3. Open **Virtual Oscilloscope**. CH1 and CH2 take turns going high every 250 ms of simulated time. Each pin completes a cycle in 500 ms, or 2 Hz.
4. Try editing both `delay(250)` calls to `delay(500)`. Choose **Recompile & Upload** in **Compiler Output**, then run again. Each LED should now complete one cycle per second. Reload the bundled example to restore the original sketch.

### 03 · Follow an analog input through the entire circuit

Run [Servo, LCD and scope](ElectroFlow.App/Assets/Demos/03_Arduino_Servo_LCD_Scope.eflow), pictured at the top. Move RV1 from minimum to midpoint to maximum. The sketch reads A0, maps its 10-bit value to degrees, and sends the result to the servo on D9.

```cpp
int raw = analogRead(A0);
int angle = map(raw, 0, 1023, 0, 180);
myServo.write(angle);
```

- **LCD and serial** should agree on the requested angle, approximately 0°, 90° and 180°. Integer mapping can give 89° at the midpoint. The sketch prints a new line only when the angle changes.
- **CH2** follows the potentiometer voltage. **CH1** shows the servo control pulses switching between roughly 0 and 5 V. Watch the pulse width change as the servo turns.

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
