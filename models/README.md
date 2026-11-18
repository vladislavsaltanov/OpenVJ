# Models

Declarative inference resources (spec §8.2: `{id, file, inputSize, ep}`).

## `segmentation_standin.onnx`

Phase-0 **stand-in** person-mask model, generated for this repo (74K params).
I/O contract matches MediaPipe Selfie Segmentation exactly —
`1x3x256x256` float32 RGB in `[0,1]` → `1x1x256x256` float32 mask in `[0,1]` —
so the ORT wiring, EP placement, async queue, mask upload and shader composite
are all exercised for real.

It is **not** a trained segmenter: its output carries the right shape and range,
not semantic meaning. Production weights (MediaPipe SS, Apache-2.0, 447 KB) drop
in through the declarative resource with no code change; mask *quality* is a
phase-1 golden-frame concern (spec §4.1, §8.3), not a phase-0 gate.

Regeneration script (needs `pip install onnx`): keep the layer shapes and the
I/O names — the loader keys on them.
