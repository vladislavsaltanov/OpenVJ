namespace OpenVJ.Plugin.Contract;

public sealed record EffectParam(
    string Id, ParamType Type, string Title, object Default,
    float Min = 0f, float Max = 1f, float Step = 0.01f);
