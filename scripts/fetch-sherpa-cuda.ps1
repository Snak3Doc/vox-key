<#
.SYNOPSIS
    Downloads sherpa-onnx's CUDA build so Parakeet can run on the GPU.

.DESCRIPTION
    OPTIONAL, AND MEASURED TO BE SLOWER on a 6 GB card. See docs\MODELS.md for the numbers:
    the int8 Parakeet export runs about 2.2x faster on the CPU than through ONNX Runtime's
    CUDA provider, because that provider has no efficient int8 kernels. This script exists so
    the comparison can be repeated on other hardware, not because VoxKey needs it.

    sherpa-onnx publishes its CUDA build only as a GitHub release archive, never on NuGet, and
    only up to v2.0.1 (v2.0.2 and v2.0.3 shipped Linux GPU builds only), which is why the
    project pins the sherpa-onnx packages to 2.0.1.

    Extracts into native-cuda\ at the repository root, which the build copies next to the
    executable and NativeLibraryLoader prefers at startup. Delete that folder to go back to
    the CPU build.
#>
[CmdletBinding()]
param(
    [string] $Destination = (Join-Path $PSScriptRoot '..\native-cuda')
)

$ErrorActionPreference = 'Stop'

$version = '2.0.1'
$url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/v$version/sherpa-onnx-v$version-cuda-13.x-cudnn-9.x-onnxruntime1.28.2-win-x64-cuda.tar.bz2"
$expectedSha256 = '206f56c80cca702ca564fb21e48462f4210a13f941de32c336a4c6debb1e9efb'

# The TensorRT provider is deliberately left out: it needs cuDNN and nvinfer, which are a
# further download, and VoxKey only ever asks for the CUDA provider.
$wanted = @(
    'sherpa-onnx-c-api.dll',
    'sherpa-onnx-cxx-api.dll',
    'onnxruntime.dll',
    'onnxruntime_providers_cuda.dll',
    'onnxruntime_providers_shared.dll'
)

$Destination = (New-Item -ItemType Directory -Force -Path $Destination).FullName
$archive = Join-Path ([System.IO.Path]::GetTempPath()) "sherpa-onnx-cuda-$version.tar.bz2"

Write-Output 'Downloading the sherpa-onnx CUDA build (about 458 MB)...'
Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing

$actual = (Get-FileHash -Path $archive -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $expectedSha256) {
    Remove-Item $archive -Force
    throw "Checksum mismatch: expected $expectedSha256 but got $actual. Nothing was extracted."
}
Write-Output 'Checksum verified.'

# Windows ships bsdtar, which handles bzip2. Extract to a staging folder, then take only the
# DLLs we asked for, by leaf name - archive paths are never trusted.
$staging = Join-Path ([System.IO.Path]::GetTempPath()) "sherpa-onnx-cuda-$version-staging"
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path $staging | Out-Null

try {
    & tar -xf $archive -C $staging
    if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE." }

    foreach ($name in $wanted) {
        $found = Get-ChildItem -Path $staging -Recurse -Filter $name -File | Select-Object -First 1
        if ($null -eq $found) { throw "The archive does not contain $name." }
        Copy-Item -Path $found.FullName -Destination (Join-Path $Destination $name) -Force
        Write-Output ("Extracted {0} ({1:N0} MB)" -f $name, ($found.Length / 1MB))
    }
}
finally {
    Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $archive -Force -ErrorAction SilentlyContinue
}

Write-Output ''
Write-Output 'Done. Rebuild, then check the log for "Parakeet loaded on cuda".'
Write-Output 'cuBLAS is also required: run scripts/fetch-cuda-redist.ps1 if you have not.'
