# Guided experiments

Choose **Load Bundled Demo...** in the toolbar, select the numbered circuit and press **Run**. Pause before switching examples. The pictures here come from the simulator’s schematic renderer. Each [bundled schematic](../ElectroFlow.App/Assets/Demos/) contains its wiring, component values and probes. The two Arduino examples also contain their sketches.

### 01 · How much current can the LED take?

![5 V source, closed switch, potentiometer, 47 ohm resistor and illuminated red LED](demo-01.png)

Open [Interactive LED and burnout](../ElectroFlow.App/Assets/Demos/01_LED_Interactive_And_Burnout.eflow). Toggle **SW1** off and back on, then drag the **RV1** dial. In this circuit, turning the dial up reduces the resistance in series with the LED.

| RV1 setting | What to watch for |
| --- | --- |
| 50% | The red LED glows at roughly 4–8 mA. |
| 85% | The LED brightens as current rises. |
| 98% | Current crosses the simulator’s 40 mA threshold and triggers a burnout fault. |

Return RV1 to 50% and press **Reset** to clear the fault. The threshold belongs to this simulation model.

### 02 · Match an Arduino sketch to its waveforms

![Arduino Uno with D13 high, the red LED lit, and separate CH1 and CH2 probes](demo-02.png)

1. Run [Arduino Uno Blink](../ElectroFlow.App/Assets/Demos/02_Arduino_Uno_Blink.eflow). D13 drives the red LED and D12 drives the green LED through separate 220 Ω resistors.
2. Open **Serial Monitor**. Look for `Arduino Uno Blink Started`, then alternating `D13=HIGH  D12=LOW` and `D13=LOW   D12=HIGH` messages.
3. Open **Virtual Oscilloscope**. CH1 and CH2 take turns going high every 250 ms of simulated time. Each pin completes a cycle in 500 ms, or 2 Hz.
4. Try editing both `delay(250)` calls to `delay(500)`. Choose **Recompile & Upload** in **Compiler Output**, then run again. Each LED should now complete one cycle per second. Reload the bundled example to restore the original sketch.

### 03 · Follow an analog input through the entire circuit

![Servo, LCD and potentiometer connected to the Uno](demo-03.png)

Run [Servo, LCD and scope](../ElectroFlow.App/Assets/Demos/03_Arduino_Servo_LCD_Scope.eflow). Move RV1 from minimum to midpoint to maximum. The sketch reads A0, maps its 10-bit value to degrees, and sends the result to the servo on D9.

```cpp
int raw = analogRead(A0);
int angle = map(raw, 0, 1023, 0, 180);
myServo.write(angle);
```

- **LCD and serial** should agree on the requested angle, approximately 0°, 90° and 180°. Integer mapping can give 89° at the midpoint. The sketch prints a new line only when the angle changes.
- **CH2** follows the potentiometer voltage. **CH1** shows the servo control pulses switching between roughly 0 and 5 V. Watch the pulse width change as the servo turns.

[Back to the application overview](../README.md)
