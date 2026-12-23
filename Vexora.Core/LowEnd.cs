namespace Vexora.Core;

/// <summary>Low-end PC mode: trades eye candy and a little picture quality for smoother playback. It never overwrites other settings.</summary>
public static class LowEnd
{
    public const int Auto = 0, On = 1, Off = 2;
    private const long SmallMemory = 4608L * 1024 * 1024;          // a "4 GB" PC reports slightly less than 4 GB

    public static bool IsWeak(int threads, long memoryBytes) => threads <= 2 || (memoryBytes > 0 && memoryBytes <= SmallMemory);

    private static readonly bool Detected = IsWeak(Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    public static bool Active(int mode) => mode == On || (mode == Auto && Detected);
}
