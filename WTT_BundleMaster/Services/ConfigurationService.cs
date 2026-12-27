using System.IO;
using System.Text.Json;

namespace WTT_BundleMaster.Services;

public class ConfigurationService
{
    public event Action? OnConfigUpdated;
    private readonly string _configPath = "userSettings.json";
    private AppConfig _config = new();

    public AppConfig Config => _config;

    // Keep WebView service registration on the WPF dispatcher at startup.
    public void Initialize()
    {
        try
        {
            if (!File.Exists(_configPath)) return;
            using var stream = File.OpenRead(_configPath);
            _config = JsonSerializer.Deserialize<AppConfig>(stream) ?? new AppConfig();
            _config.WorkerCount = Math.Clamp(_config.WorkerCount, 0, BatchWorkers.Maximum);
            ValidatePaths();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _config = new AppConfig();
        }
    }

    private readonly SemaphoreSlim _saveLock = new(1, 1);

    public async Task SaveConfigurationAsync()
    {
        await _saveLock.WaitAsync();
        try
        {
            await File.WriteAllTextAsync(_configPath, JsonSerializer.Serialize(_config));
        }
        finally
        {
            _saveLock.Release();
        }
        OnConfigUpdated?.Invoke();
    }

    private void ValidatePaths()
    {
        if (!Directory.Exists(_config.LastBundlePath))
            _config.LastBundlePath = string.Empty;
        
        if (!Directory.Exists(_config.LastOutputPath))
            _config.LastOutputPath = string.Empty;
    }
    public async Task UpdateConfigAsync(Action<AppConfig> updateAction)
    {
        updateAction(_config);
        await SaveConfigurationAsync(); 
    }
}
