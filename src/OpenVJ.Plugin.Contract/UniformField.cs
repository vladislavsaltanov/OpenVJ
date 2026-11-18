namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
// ByteOffset/ByteSize locate the field inside the packed uniform block passed to IRenderContext.DrawShader.
public readonly record struct UniformField(string Name, ParamType Type, int ByteOffset, int ByteSize);
