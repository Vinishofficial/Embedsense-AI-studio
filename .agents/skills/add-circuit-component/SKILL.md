---
name: add-circuit-component
description: Standardized checklist for adding a new realistic electronic component to ElectroFlow across SVG/JSON assets, ElectroFlow.Core, ElectroFlow.SimEngine (SpiceSharp mapping), and zero-allocation SkiaSharp rendering.
---

# Add a Circuit Component to ElectroFlow

When adding a new component `<typeId>` (e.g., `buzzer`, `photoresistor`, `rgb_led`), update all layers cleanly while respecting `AGENTS.md` boundaries:

## 1. Realistic Vector Artwork & Pin Manifest (`ElectroFlow.App/Assets/Components/`)
1. Create `<typeId>.svg`:
   - Set `viewBox="0 0 W H"`, `width="W"`, `height="H"` where `W` and `H` are multiples of `20` (so `W/2` and `H/2` are exact multiples of `10`).
   - Render realistic physical packaging (body gradients, leads, silkscreen text, polarity markings).
2. Create `<typeId>.json`:
   - Define `typeId`, `displayName`, `category`, `defaultDesignatorPrefix`, `width`, `height`, `originX`, `originY`, `defaultProperties`, and `pins[]`.
   - Every pin `localX` and `localY` MUST satisfy `localX % 10 == 0` and `localY % 10 == 0`.

## 2. Core Domain Model (`ElectroFlow.Core`)
1. Register the component metadata/factory entry in `ComponentCatalog` (pure data definition—no UI types).
2. Define any typed property keys and defaults (e.g., resistance, voltage, inductance, threshold).
3. Verify `Pin.GetWorldPosition(...)` keeps every pin on the 10px grid at `0°`, `90°`, `180°`, and `270°`.

## 3. Physics / SPICE Mapping (`ElectroFlow.SimEngine`)
1. Add the component's electrical stamping inside `CircuitBuilder` (`SpiceSharp.Circuit` entities).
2. Avoid singular matrices: guard open switches/disconnected pins with bounded conductance (`<= 1e8 Ω` open, `>= 0.01 Ω` closed).
3. Populate any dynamic `ComponentRuntimeState` fields in `SimSnapshot` (current, power, angle, display buffer, warning state).

## 4. Zero-Allocation SkiaSharp Overlay (`ElectroFlow.App`)
1. Load the cached `SKSvg` picture once in `ComponentVisualRegistry`.
2. If the component animates dynamically (LED bloom, servo horn, LCD characters, dial rotation, dynamic resistor bands), add a dedicated render helper using ONLY pre-allocated paints/paths from `SkiaRenderResources`.
3. Add interactive click/drag handling in `SchematicCanvasControl` if the component is user-actuated during live simulation.

## 5. Verification
Add unit tests in `ElectroFlow.Tests` validating pin grid alignment, SPICE electrical behavior, and `.eflow` JSON serialization round-trip, then run the `build-and-verify` procedure.
