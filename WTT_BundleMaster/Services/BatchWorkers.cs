namespace WTT_BundleMaster.Services;

public static class BatchWorkers
{
    public static int Maximum => Environment.ProcessorCount;

    public static int Resolve(int requested)
    {
        if (requested > 0) return Math.Min(requested, Maximum);

        // Leave some CPU time for the desktop. A worker may simultaneously hold
        // a decompressed bundle, its rewritten objects and an LZMA dictionary.
        var processors = Math.Max(1, Maximum - Math.Max(1, Maximum / 10));
        var memory = GC.GetGCMemoryInfo();
        var headroom = Math.Min(memory.TotalAvailableMemoryBytes,
            memory.HighMemoryLoadThresholdBytes - memory.MemoryLoadBytes);
        const long allowance = 512L * 1024 * 1024;
        return (int)Math.Clamp(headroom / allowance, 1L, processors);
    }
}
