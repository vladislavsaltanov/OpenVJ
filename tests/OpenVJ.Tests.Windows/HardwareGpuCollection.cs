using Xunit;

namespace OpenVJ.Tests.Windows;

/// <summary>
/// Serializes hardware D3D12 / Media Foundation integration suites so concurrent tests do not contend for the
/// same hardware video encoder/decoder queues.
/// </summary>
[CollectionDefinition("HardwareGpu", DisableParallelization = true)]
public sealed class HardwareGpuCollection;
