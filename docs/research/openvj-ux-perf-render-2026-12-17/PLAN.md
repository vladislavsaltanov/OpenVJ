# Deep Research Plan — OpenVJ UX / Performance / Record & Render Quality
Date: 2026-12-17. Mode: Deep (conduct-research). Target: 16 lanes x ~20 = ~320 distinct opened sources, 3-6 rounds.
Gates: saturation <10% new facts/batch; every tree node answered/partial/blocked; red-team verification before synthesis.
Opened-source rule: count only unique opened+inspected URLs/DOIs. Search snippets do NOT count.

## Brief
OpenVJ: Windows MVP, .NET 10 + Avalonia 12, D3D12/SkiaSharp 4.157 SkSL, 41 effects, modular control graph, A/B decks, RVM mask (DirectML), record Built-in (MF HW H.264) / ffmpeg (NVENC etc.), offline render.
Known bottlenecks from code/docs (docs/settings-and-recording.md, docs/project-audit-2026-11-29.md): ffmpeg path GPU->NV12->CPU readback->rawvideo stdin; A/V drift -62ppm no post compensation; 4K120 CPU-bound ~8.7ms/frame vs GPU ~2.6ms; cross-adapter present +1-2.5ms; capture pool fixed at startup; NVENC const-QP vs CQ; tearing didn't help measured scene.

## Question tree (16 branches)
1 Live-VJ workflow UX [ADJACENT] - Resolume/TouchDesigner/VDMX/Notch patterns vs OpenVJ decks/banks/clip launching
2 Node-graph UX - canvas legibility, undo, search/palette, previews, cables, inspector; Blender/Unreal/Houdini/n8n lessons
3 Avalonia/.NET desktop UI perf+a11y - render thread separation, binding perf, virtualization, frozen UI prevention
4 D3D12 frame pacing - present modes, tearing, flip model, pacer quantization, occlusion
5 SkSL/GPU effects - ping-pong/history isolation, resolution scaling, auto-degrade, uniform caching (alloc trap)
6 Capture zero-copy - MF/D3D11on12, shared textures KEYEDMUTEX, NV12 conversion placement, pool sizing
7 Encoding - MF MFT vs ffmpeg NVENC/AMF/QSV/libx264/AV1; constQP/CQ/VBR/CBR; preset vs real-time; +faststart/hvc1
8 Color - BT.709 vs 2020, limited/full, HDR/PQ, tone mapping, player compat (QuickTime avc1/hvc1)
9 Audio - WASAPI loopback clock drift ppm compensation, AAC enc delay, CFR vs VFR timestamps, named pipe mux
10 Inference [QUANT] - ONNX DirectML/CoreML/XNNPACK, RVM latency/throughput, EP benchmark, FP16 divergence, letterbox
11 MIDI/control - MIDI 2.0 UMP vs WinMM latency, clock slave, modulation smoothing, frame-boundary apply
12 Reliability [FAILURE] - backpressure, drop-to-IDR, crash recovery, teardown safety, bitrate/resolution fallback ladders
13 Observability - frame budget DoD, HUD/metrics, PIX/ETW/dotnet-trace, GPU capture analysis, regression perf tests
14 Counter-evidence [COUNTER] - anti-patterns, over-engineering, what NOT to copy from other VJ tools, complexity costs
15 Streaming/output [ADJACENT] - OBS/virtual camera, second monitor, cross-adapter presentation, NDI/SRT lessons
16 RU/practitioner [LOCAL/NON-EN] - Russian VJ/streaming forums, Habr, YouTube practitioner workflows, local terminology

## Lane quotas
L1 20, L2 20, L3 18, L4 20, L5 20, L6 20, L7 22, L8 18, L9 20, L10 20, L11 18, L12 20, L13 20, L14 20, L15 20, L16 20 = 316 target.

## Query bank (Round 1 sample)
- Resolume Arena UX clip launcher performance 2024 2025; TouchDesigner performance capture encode; VDMX live performance latency
- node editor UX undo search previews Blender Unreal Houdini; Avalonia performance binding rendering thread
- D3D12 flip model present tearing ALLOW_TEARING frame pacing; SkiaSharp SKRuntimeEffect cache allocations
- D3D11on12 shared texture keyed mutex zero copy video processor NV12; Media Foundation hardware encoder IMFDXGIBuffer
- NVENC constqp vs cq quality bitrate; ffmpeg NVENC preset p5 p7 realtime; x264 CRF vs NVENC QP; AV1 hardware encode 2025
- BT709 BT2020 limited range conversion ffmpeg; hvc1 hev1 QuickTime compatibility; HDR PQ tone mapping live video
- WASAPI loopback clock drift ppm audio video sync compensation; AAC encoder delay priming ffmpeg; CFR VFR timestamps mkv mp4
- ONNX Runtime DirectML EP benchmark latency RVM segmentation; CoreML FP16 divergence mask quality
- MIDI 2.0 UMP latency vs WinMM; MIDI clock slave jitter live performance
- video encode backpressure drop frame IDR keyframe policy live streaming; crash recovery recording moov atom
- PIX ETW GPU frame analysis dotnet-trace; OBS Studio encoder overload NVENC settings recording quality
- Russian: видеомиксирование Resolume настройка производительности запись; захват видео дрейф звука ppm ffmpeg
