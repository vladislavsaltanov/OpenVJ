# Control & Video Pin Layout and Hit-Target UX Design

**Date:** 2026-12-01
**Branch:** `feat/phase1-mvp`

## 1. Root Cause Found on Screenshot

In [NodeCard.axaml](file:///e:/OtherProjects/OpenVJ/src/OpenVJ.Desktop/Ui/NodeCard.axaml#L203-L238), both `ControlInputs` and `ControlOutputs` used `<Style Selector="ItemsControl > ContentPresenter">`. In Avalonia's visual tree, `ContentPresenter` is wrapped inside `ItemsPresenter` and `Canvas`, never a direct child `>` of `ItemsControl`. As a result, `Canvas.Left` and `Canvas.Top` never applied, piling every left and right control pin at `(0, 0)` on top of the card title/`~` icon while cables drew from `X + Width` / `CenterY`.

## 2. Visual & Ergonomic Improvements

1. **Fix `ItemsControl` positioning (`NodeCard.axaml`)**:
   - Use descendant selector (`ItemsControl.ctrlPins ContentPresenter`) with `Classes="ctrlPins"` on both `ControlInputs` and `ControlOutputs`.
   - Left-edge pins center at `x = 0` (`Canvas.Left = -11`), right-edge pins center at `x = Width` (`Canvas.Left = Width - 11` via bound `CanvasLeft`), and vertically at `CanvasTop = centerY - 11`.
2. **Dynamic height for multi-port control nodes (`NodeViewModel.cs`)**:
   - `Height = Math.Max(NodeCanvasViewModel.NodeHeight, maxSidePins * 16d + 14d)` (e.g., 4-input `ctrl.combine` gets `78 px` height, 3-output `ctrl.beat` gets `62 px`) so adjacent pins have comfortable vertical separation (`~15–16 px`) and never overlap hit zones.
   - `BuildControlPins` distributes pins across `Height` (not fixed `NodeHeight`).
   - Interior `CardBody` padding adjusts (`Margin="10,4"`) so edge pins never crowd the `~` glyph, title, gear, or bypass box.
3. **Larger organic pin sockets (`22×22` hit zone, `10×10` crisp dot) + hover feedback (`NodeCard.axaml`, `NodeCard.axaml.cs`)**:
   - Each control pin (and bottom/top video output/input dot) renders a `22×22` transparent `Border` hit container (`Cursor="Cross"`, `Tag={Binding}`) around a centered `10×10` visual pin (`Ellipse`) that brightens and scales up slightly on `:pointerover` for immediate grab feedback.
   - `NodeCard.axaml.cs` updates `IsInteractiveChild`, `InputPortOf`, `ControlInputPinOf`, and `OnControlOutputDotPressed`/`OnOutputDotPressed` to match the socket container cleanly.
4. **Magnetic pin snap (`NodeCanvasViewModel.cs` + `NodeCanvas.axaml.cs`)**:
   - When dragging or releasing a control cable near a node (or within `20 px` of a compatible control input pin even just outside the card edge), snap `PendingEdge` head to the nearest compatible pin and wire directly on drop.
