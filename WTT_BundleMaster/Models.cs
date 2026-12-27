namespace WTT_BundleMaster;

public class BundleRemapEntry
{
    public string OriginalBundlePath { get; set; } = string.Empty;
    public string OldCabId { get; set; } = string.Empty;
    public string NewCabId { get; set; } = string.Empty;
    public List<AssetRemap> AssetRemaps { get; set; } = new List<AssetRemap>();
}

public class AssetRemap
{
    public string AssetName { get; set; } = string.Empty;
    public string AssetType { get; set; } = string.Empty;
    public long OldPathId { get; set; }
    public long NewPathId { get; set; }
}

public class AppConfig
{
    public bool DarkMode { get; set; } = true;
    public bool LoadLastRemapOnStart { get; set; } = true;
    public string LastBundlePath { get; set; } = string.Empty;
    public string LastOutputPath { get; set; } = string.Empty;
    public bool Overwrite { get; set; }
    public string LastRemapOutputPath { get; set; } = string.Empty;
    public string LastRemapGamePath { get; set; } = string.Empty;
    public string LastRemapSdkPath { get; set; } = string.Empty;
    // Zero selects an automatic limit at the start of each job.
    public int WorkerCount { get; set; }
    public bool CompressBundles { get; set; } = true;
    public string GamePath { get; set; } = string.Empty;
    public LogLevel LogLevel { get; set; } = LogLevel.Warning;
}
