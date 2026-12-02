using VoxKey.Core.Gpu;

// Tiny NVML probe. The installer runs this before copying any files (spec §10 step 27), and
// it doubles as a quick "does this machine qualify?" command during development.
//
// Exit codes: 0 = ready, 1 = no usable NVIDIA GPU, 2 = usable but under the LLM VRAM bar.

var result = new GpuService().Detect();

if (!result.IsUsable)
{
    Console.Error.WriteLine("VoxKey needs an NVIDIA GPU with a CUDA 12 driver.");
    Console.Error.WriteLine(result.Detail ?? result.Failure.ToString());
    return 1;
}

var info = result.Info!;
Console.WriteLine($"GPU:   {info.Name}");
Console.WriteLine($"VRAM:  {info.TotalMemoryMiB} MiB ({info.VramText})");
Console.WriteLine($"CUDA:  {info.CudaDriverVersionText} (driver {info.DriverVersion})");
Console.WriteLine($"Count: {info.DeviceCount} device(s)");
Console.WriteLine($"AI cleanup: {(result.SupportsLlmCleanup ? "supported" : $"off — needs {GpuService.LlmVramThresholdMiB} MiB")}");

return result.SupportsLlmCleanup ? 0 : 2;
