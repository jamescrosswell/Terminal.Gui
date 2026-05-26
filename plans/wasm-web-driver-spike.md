# WASM / Web Driver Spike — Feasibility Analysis

> **Status:** Planning / pre-spike. No code yet — this document captures the
> architectural analysis that motivates pursuing a `WebComponentFactory` against
> the existing v2 driver abstractions rather than building a separate framework.

## Goal

Build a **client-side TUI** that runs entirely in a browser tab via Blazor /
.NET WebAssembly. The TUI engine — layout, widgets, state — compiles to a
`.wasm` bundle that runs on the JS thread. Keyboard / mouse / resize events
flow in via JSInterop from standard browser event listeners. Rendering goes
out to either `xterm.js` (MVP) or an HTML5 Canvas (60 FPS partial repaints)
via JSInterop. The browser-side app talks to its server only over stateless
REST / GraphQL — no terminal stream over WebSockets.

Comparable prior art in other ecosystems:

- **Ratzilla** — Ratatui (Rust) on a WASM backend
- **Ink Web** — Ink (React TUI) rendered to the DOM

The architectural pattern in both cases is the same:

1. An abstract **virtual console buffer** (2D `Cell[,]`) the widget layer writes to.
2. A **layout / widget engine** that has no knowledge of the output target.
3. An **explicit backend interface** that reads the buffer and produces output
   (terminal ANSI, browser Canvas, xterm.js, etc.).

This document evaluates whether Terminal.Gui v2 already provides those three
layers cleanly enough to slot a web backend in, or whether a from-scratch
framework would be smarter.

## TL;DR

**Fork and extend.** Terminal.Gui v2 has already done the decoupling work that
Ratzilla had to invent for Rust. The widget layer (`ViewBase/`, `Views/`) only
talks to `IOutputBuffer` — there is no static coupling to `System.Console`,
PTYs, or platform primitives. A WASM target is a `WebComponentFactory :
IComponentFactory<char>` (≈5 small classes) plus a `requestAnimationFrame`-
driven runner shim that replaces the blocking `Application.Run` loop.

Rebuilding from scratch would throw away the entire widget library, focus /
command-binding / theming infrastructure, accessibility scaffolding, and the
existing AOT / trimmer work — for no architectural gain.

## 1. Decoupling: how clean is the v2 abstraction?

Very clean, and explicitly designed as a public extension point. The v2
architecture decomposes "the driver" into a composition of small interfaces:

| Interface | Purpose | File |
|---|---|---|
| `IDriver` | Lifecycle + access to subcomponents | `Terminal.Gui/Drivers/IDriver.cs` |
| `IOutputBuffer` | The 2D `Cell[,]` virtual console | `Terminal.Gui/Drivers/Output/IOutputBuffer.cs` |
| `IOutput` | Backend that flushes the buffer | `Terminal.Gui/Drivers/Output/IOutput.cs` |
| `IInput<TInputRecord>` | Reads native input into a queue | `Terminal.Gui/Drivers/Input/IInput.cs` |
| `IInputProcessor` | Translates raw input → `Key` / `Mouse` on the main thread | `Terminal.Gui/Drivers/Input/IInputProcessor.cs` |
| `ISizeMonitor` | Reports terminal size changes | `Terminal.Gui/Drivers/ISizeMonitor.cs` |
| `IClipboard` | Clipboard abstraction | (accessed via `IDriver.Clipboard`) |
| `IComponentFactory<TInputRecord>` | Factory bundling all of the above | `Terminal.Gui/Drivers/IComponentFactory.cs` |

Drivers are registered, not hardcoded — `DriverRegistry.Register(...)` is
public:

```csharp
// Terminal.Gui/Drivers/DriverRegistry.cs
public static void Register(DriverDescriptor descriptor)
    => _registry[descriptor.Name] = descriptor;
```

The widget layer draws **only** into `IOutputBuffer.Contents` (a `Cell[,]`).
It has no awareness of the output target. That is exactly the property
Ratzilla / Ink Web rely on.

**Attachment point for a web backend:** implement
`IComponentFactory<char>` + a `DriverDescriptor`, registered at startup.

## 2. The main input loop: blocking or push-driven?

Hybrid — and we can exploit the separation. From
`Terminal.Gui/App/MainLoop/MainLoopCoordinator.cs`:

```csharp
_inputTask = Task.Run(() => RunInput(app));
```

A **background task** owns blocking native reads and pushes raw records into a
`ConcurrentQueue<TInputRecord>`. The main loop's `RunIteration()` drains the
queue on the UI thread via `IInputProcessor.ProcessQueue()`.

That separation is what makes the browser viable:

- `IInputProcessor` already exposes `InjectKeyDownEvent(Key)`,
  `InjectMouseEvent(...)` etc. as public methods — designed for unit tests,
  equally valid as a JSInterop pump.
- `TestInputSource` already proves the design accepts pre-programmed,
  push-driven input.
- Our `IInput<char>.Run()` becomes an effective no-op:
  `await Task.Delay(Timeout.Infinite, ct)`. JS `keydown` handlers enqueue
  directly into the input queue (or call `InjectKeyDownEvent`).

**The one thing that must be replaced:** `Application.Run` runs a
`while (running) { coordinator.RunIteration(); }` loop. The browser cannot
block. We drive `IMainLoopCoordinator.RunIteration()` from
`requestAnimationFrame` via JSInterop — once per frame. That is a ≈50-line
`WebApplicationRunner` substitute. `Application.Init` / `Application.Shutdown`
lifecycle (see `App/ApplicationImpl.Lifecycle.cs` and
`App/ApplicationImpl.Driver.cs`) is reused as-is — `Init` already accepts a
`componentFactory` parameter.

## 3. Blazor / WASM linkage and dependency footprint

`Terminal.Gui/Terminal.Gui.csproj` is already prepared for AOT / WASM:

```xml
<TargetFramework>net10.0</TargetFramework>
<IsTrimmable>true</IsTrimmable>
<IsAotCompatible>true</IsAotCompatible>
<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
```

The maintainers have already done the trim / source-generator work that
typically bites you when porting an older .NET library to `browser-wasm`.

### P/Invoke is well-contained

Native interop is restricted to:

- `Drivers/WindowsDriver/*`, `Drivers/WindowsHelpers/*` — Windows only
- `Drivers/UnixHelpers/*` — POSIX only
- `Drivers/TerminalDevice.cs`, `App/Clipboard/Clipboard.cs` — platform-gated

None are referenced by `ViewBase`, `Views`, `App` (except via the driver
indirection), `Drawing`, `Text`, `Configuration`, or `Input`. As long as
`WebComponentFactory` does not transitively pull in
`WindowsComponentFactory` / `NetComponentFactory` / `AnsiComponentFactory`,
the trimmer drops them.

**Gotcha:** `DriverRegistry`'s static constructor unconditionally registers
the three built-in factories — which would defeat the trim. We will need to
either:

- gate that registration behind a compile-time symbol / partial method, or
- introduce a separate registry entry point that the web target uses instead.

### `AnsiDriver` uses only `System.Console`

`AnsiDriver` (`Drivers/AnsiDriver/AnsiOutput.cs`,
`Drivers/AnsiDriver/AnsiComponentFactory.cs`) touches only `System.Console`,
which exists in `browser-wasm` and largely degrades to no-ops. It would
*link* but not function meaningfully — we will not use it, but the small
surface confirms there is no hidden coupling deeper in the framework.

### Generic-on-`TInputRecord` wrinkle

`ApplicationImpl.CreateDriver` (`App/ApplicationImpl.Driver.cs`) explicitly
type-switches on `IComponentFactory<WindowsConsole.InputRecord>`,
`<ConsoleKeyInfo>`, `<char>` and throws otherwise.

**Decision:** use `char` as the `TInputRecord` for the web factory — same as
`AnsiDriver`. No fork of `ApplicationImpl` is needed.

### Dependency footprint to budget for

| Package | WASM concern |
|---|---|
| `ColorHelper`, `Wcwidth`, `Markdig` | Pure managed, fine |
| `TextMateSharp` + `TextMateSharp.Grammars` | Pure managed regex engine + embedded grammar JSON. Compiles to WASM. Bundle-size hit (~MB). Strip if syntax-highlighting widgets are not needed. |
| `System.IO.Abstractions` | Pure managed, but `FileDialog` views are not meaningful in-browser. |
| `Microsoft.Extensions.Logging.Abstractions` | Fine |

### Threading

WASM is effectively single-threaded (`browser-wasm` multithreading is gated).
`Task.Run` works — continuations execute on the same JS thread. As long as
the input task does not actually block, the existing `MainLoopCoordinator`
design is compatible. Design assumption: single-threaded.

## 4. Implementation Plan

In order of risk / dependency:

1. **`Terminal.Gui.Web` project skeleton.** New `csproj` referencing
   `Terminal.Gui`. Define `WebComponentFactory : IComponentFactory<char>`,
   `WebOutput : IOutput`, `WebInput : IInput<char>`,
   `WebInputProcessor` (likely wraps `InputProcessorImpl<char>`),
   `WebSizeMonitor : ISizeMonitor`, `WebClipboard : IClipboard`.

2. **`xterm.js` MVP first.** `IOutput.Write(IOutputBuffer)` ⇒
   `IOutput.ToAnsi(buffer)` (already public on `IOutput`) ⇒ `term.write(...)`
   via JSInterop. ~50 lines to working PoC.

3. **`WebApplicationRunner` shim.** Replaces `Application.Run`'s blocking
   loop. Calls `Application.Init(componentFactory: new WebComponentFactory())`,
   then drives `coordinator.RunIteration()` from `requestAnimationFrame` via
   JSInterop.

4. **Input wiring.** `addEventListener('keydown', ...)` ⇒ `[JSInvokable]`
   .NET method ⇒ enqueue `char` into the input queue *or* call
   `IInputProcessor.InjectKeyDownEvent` directly with a translated `Key`.

5. **Size wiring.** `ResizeObserver` ⇒ `WebSizeMonitor.SetSize(cols, rows)`.

6. **Clipboard.** `navigator.clipboard.{read,write}Text` via JSInterop.
   `Drivers/AnsiDriver/FakeClipboard.cs` is a template.

7. **Trim audit.** Verify the bundle is not pulling Windows / Unix helpers
   transitively. Fix `DriverRegistry` static-ctor registration if it does.

8. **Canvas renderer (post-MVP).** `WebOutput` diffs `Cell[,]` against the
   prior frame and JSInterops dirty cells into a Canvas for 60 FPS partial
   repaints. xterm.js path remains as a fallback / simpler default.

## Risks / Open Questions

- **Bundle size.** `TextMateSharp`, `Markdig`, embedded grammar JSON, plus
  the full widget library and .NET WASM runtime. Likely 3–8 MB compressed.
  Acceptable for a Blazor app; worth measuring before committing.
- **`DriverRegistry` static-ctor side effects.** Need a clean way to opt out
  of registering desktop drivers without forking the file.
- **`Application.Run` blocking loop.** Must be bypassed entirely. Verify no
  other lifecycle code assumes blocking semantics.
- **Threading guarantees.** Confirm that no driver-adjacent code assumes a
  real second thread (e.g. cross-thread queue handoffs that would deadlock
  on `browser-wasm`).
- **`FileDialog`, configuration manager filesystem access.** These will not
  function in-browser. Decide: hide them, virtualize them over a REST API,
  or strip via partial trimming.
- **Upstreamability.** This work is initially a downstream fork. If the
  `WebComponentFactory` can be kept clean and the `DriverRegistry` change
  is small, there is a plausible path to contributing back to `gui-cs`.
