using OpenVJ.Platform.Contract;
using Vortice.Direct3D12;
using Vortice.Direct3D;
using Vortice.DXGI;

namespace OpenVJ.Platform.Win.Rendering;

/// <summary>
/// DXGI hardware-adapter enumeration for the render-adapter setting: every non-software adapter in
/// enumeration order, with the stable PCI identity and whether a display is attached to it.
/// </summary>
internal static class DxgiAdapterCatalog
{
    /// <summary>
    /// [Query] True when the adapter is no hardware: DXGI software adapters, plus Microsoft's Basic
    /// Render Driver fallback rasterizer (1414:008C), which lacks the Software flag but has no
    /// hardware present/encode support — picking it fails later in the D3D11on12 bridge.
    /// </summary>
    internal static bool IsExcluded(AdapterDescription1 desc)
        => (desc.Flags & AdapterFlags.Software) != 0
           || (desc.VendorId == 0x1414 && desc.DeviceId == 0x008C);

    /// <summary>[Query] All hardware adapters (software/rasterizer adapters excluded), in DXGI order.</summary>
    public static IReadOnlyList<RenderAdapterInfo> Enumerate()
    {
        using IDXGIFactory2 factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(debug: false)
            ?? throw new InvalidOperationException("CreateDXGIFactory2 returned null.");

        List<RenderAdapterInfo> adapters = [];
        Dictionary<(uint, uint, uint, uint, string), int> ordinals = new();
        for (uint i = 0; ; i++)
        {
            if (factory.EnumAdapters1(i, out IDXGIAdapter1 candidate).Failure)
                break;

            using (candidate)
            {
                var desc = candidate.Description1;
                if (IsExcluded(desc))
                    continue;

                var signature = (desc.VendorId, desc.DeviceId, desc.SubsystemId, desc.Revision, desc.Description);
                ordinals.TryGetValue(signature, out int ordinal);
                ordinals[signature] = ordinal + 1;

                adapters.Add(new RenderAdapterInfo(
                    new RenderAdapterIdentity(
                        desc.VendorId, desc.DeviceId, desc.SubsystemId, desc.Revision, desc.Description, ordinal),
                    desc.Description,
                    desc.DedicatedVideoMemory,
                    HasAttachedOutput(candidate),
                    (int)i));
            }
        }

        return adapters;
    }

    /// <summary>[Query] True when a throwaway D3D12 device creates on the adapter at <paramref name="dxgiIndex"/>.</summary>
    public static bool CanCreateDevice(int dxgiIndex)
    {
        if (dxgiIndex < 0)
            return false;

        using IDXGIFactory2 factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(debug: false)
            ?? throw new InvalidOperationException("CreateDXGIFactory2 returned null.");
        if (factory.EnumAdapters1((uint)dxgiIndex, out IDXGIAdapter1 adapter).Failure)
            return false;

        using (adapter)
        {
            using ID3D12Device? device = D3D12.D3D12CreateDevice<ID3D12Device>(adapter, FeatureLevel.Level_11_0);
            return device is not null;
        }
    }

    // shortcut: Vortice's IDXGIOutput has no GetDesc here; an adapter with no enumerated outputs drives
    // no display in practice (verified on iGPU+discrete machines). Upgrade to AttachedToDesktop if needed.
    private static bool HasAttachedOutput(IDXGIAdapter1 adapter)
    {
        if (adapter.EnumOutputs(0, out IDXGIOutput output).Failure)
            return false;

        output.Dispose();
        return true;
    }
}
