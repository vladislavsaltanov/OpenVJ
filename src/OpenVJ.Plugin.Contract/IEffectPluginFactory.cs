namespace OpenVJ.Plugin.Contract;

public interface IEffectPluginFactory
{
    PluginManifest Manifest { get; }                        // id, name, version, abiVersion, author
    IEnumerable<IEffect> CreateEffects(IEffectHost host);   // host: asset paths, logging, GPU features
}
