param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$env:OPENVJ_HW_ENCODE_TEST = "1"
$env:OPENVJ_REQUIRE_HW_GPU = "1"

dotnet test tests/OpenVJ.Tests.Windows/OpenVJ.Tests.Windows.csproj `
    -c $Configuration `
    --filter "FullyQualifiedName~HardwareEncodeIntegrationTests|FullyQualifiedName~Track3AssetRenderTests|FullyQualifiedName~OrtMaskSourceRvmTests|FullyQualifiedName~Track4MaskQualityTests" `
    --nologo
