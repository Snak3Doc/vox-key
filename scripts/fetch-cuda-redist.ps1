<#
.SYNOPSIS
    Downloads the cuBLAS libraries that llama.cpp's CUDA backend needs.

.DESCRIPTION
    LLamaSharp's CUDA backend package ships ggml-cuda.dll but not the CUDA runtime it links
    against, and an NVIDIA driver alone does not provide it either (drivers ship nvcuda.dll
    only). Without these two files llama.cpp silently runs the cleanup model on the CPU, which
    takes about ten seconds per dictation instead of half a second.

    This pulls them from NVIDIA's own redistributable wheel on PyPI, checks its SHA-256, and
    extracts just the DLLs into cuda-redist\ at the repository root, where the build picks
    them up. See docs\MODELS.md.

    No Python is required; the wheel is an ordinary zip archive.
#>
[CmdletBinding()]
param(
    [string] $Destination = (Join-Path $PSScriptRoot '..\cuda-redist')
)

$ErrorActionPreference = 'Stop'

# NVIDIA cuBLAS for CUDA 13, pinned.
$url = 'https://files.pythonhosted.org/packages/a3/df/f1246959833e2c437db8be3e5b477f66b87f8817821ed40de6c7561c9a36/nvidia_cublas-13.8.0.4-py3-none-win_amd64.whl'
$expectedSha256 = '8c5494423bb8a46822cb6b0cb95d7fa4be2d7b96a31155dff083839ec8297910'
$wanted = @('cublas64_13.dll', 'cublasLt64_13.dll')

$Destination = (New-Item -ItemType Directory -Force -Path $Destination).FullName

$present = $wanted | Where-Object { Test-Path (Join-Path $Destination $_) }
if ($present.Count -eq $wanted.Count) {
    Write-Output "cuBLAS is already in $Destination"
    exit 0
}

$archive = Join-Path ([System.IO.Path]::GetTempPath()) 'nvidia_cublas_cu13.whl'

Write-Output 'Downloading cuBLAS (about 404 MB)...'
Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing

$actual = (Get-FileHash -Path $archive -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $expectedSha256) {
    Remove-Item $archive -Force
    throw "Checksum mismatch: expected $expectedSha256 but got $actual. Nothing was extracted."
}
Write-Output 'Checksum verified.'

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($archive)
try {
    foreach ($name in $wanted) {
        # Match on leaf name only; never trust paths inside an archive.
        $entry = $zip.Entries | Where-Object { [System.IO.Path]::GetFileName($_.FullName) -eq $name } | Select-Object -First 1
        if ($null -eq $entry) { throw "The wheel does not contain $name." }

        $target = Join-Path $Destination $name
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        Write-Output ("Extracted {0} ({1:N0} MB)" -f $name, ($entry.Length / 1MB))
    }
}
finally {
    $zip.Dispose()
    Remove-Item $archive -Force
}

Write-Output "Done. Rebuild VoxKey and check the log for 'on the GPU'."
