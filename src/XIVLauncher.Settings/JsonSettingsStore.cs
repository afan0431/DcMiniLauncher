using System.Text;
using System.Text.Json;
using Serilog;
using XIVLauncher.Core;
using XIVLauncher.Settings.Legacy;

namespace XIVLauncher.Settings;

/// <summary>
///     基于 JSON 文件的配置存储, 负责原子写入、损坏隔离与历史版本迁移.
/// </summary>
/// <param name="paths">路径</param>
/// <param name="readOnly">
///     只读: 读配置（含从备份、历史配置读）但从不写盘, 也不挪走读不了的文件; <see cref="Save" />、<see cref="Update" /> 只改内存。
///     无界面进程用: 同一台电脑上会同时开好几个, 都只读这一份配置
/// </param>
public sealed class JsonSettingsStore
(
    AppPaths paths,
    bool     readOnly = false
) : ISettingsStore
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);

    private static readonly JsonSerializerOptions JSONOptions = CreateJSONOptions();

    private readonly string configPath = paths.ConfigPath;

    private int batchDepth;

    public LauncherSettings Settings { get; private set; } = new();

    public event EventHandler? SettingsChanged;

    public void Load()
    {
        if (TryLoad(configPath, out var loaded))
        {
            Settings = loaded;
            return;
        }

        var backupPath = configPath + ".bak";

        if (TryLoad(backupPath, out loaded))
        {
            Settings = loaded;
            Log.Warning("已从备份恢复启动器配置: {BackupPath}", backupPath);
            Save();
            return;
        }

        if (TryLoadLegacy(paths.LegacyConfigPath,          out loaded) ||
            TryLoadLegacy(paths.LegacyConfigPath + ".bak", out loaded))
        {
            Settings = loaded;
            Log.Information("已将历史配置迁移至新结构: {LegacyPath}", paths.LegacyConfigPath);
            Save();
            return;
        }

        Settings = CreateDefault(paths);
    }

    public void Save()
    {
        if (batchDepth > 0)
            return;

        SaveCore();
    }

    public void Update
    (
        Action<LauncherSettings> updater
    )
    {
        ArgumentNullException.ThrowIfNull(updater);

        batchDepth++;
        var isCompleted = false;

        try
        {
            updater(Settings);
            isCompleted = true;
        }
        finally
        {
            batchDepth--;

            if (batchDepth == 0 && isCompleted)
                SaveCore();
        }
    }

    private void SaveCore()
    {
        if (readOnly)
            return;

        var directoryPath = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrWhiteSpace(directoryPath))
            Directory.CreateDirectory(directoryPath);

        // 临时文件名带进程号: 几个启动器同时写时各写各的临时文件, 不互相踩
        var tempPath   = $"{configPath}.{Environment.ProcessId}.tmp";
        var backupPath = configPath + ".bak";
        var json       = JsonSerializer.Serialize(Settings, JSONOptions);

        try
        {
            File.WriteAllText(tempPath, json, Utf8WithoutBom);

            if (File.Exists(configPath))
                File.Replace(tempPath, configPath, backupPath, true);
            else
                File.Move(tempPath, configPath);

            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
    }

    private bool TryLoad
    (
        string               sourcePath,
        out LauncherSettings settings
    )
    {
        settings = null!;

        if (!File.Exists(sourcePath))
            return false;

        try
        {
            var json   = File.ReadAllText(sourcePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<LauncherSettings>(json, JSONOptions);
            if (loaded == null)
                return false;

            settings = Normalize(loaded);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "读取启动器配置失败: {ConfigPath}", sourcePath);

            if (!readOnly)
                MoveBrokenConfig(sourcePath);

            return false;
        }
    }

    private bool TryLoadLegacy
    (
        string               sourcePath,
        out LauncherSettings settings
    )
    {
        settings = null!;

        if (!File.Exists(sourcePath))
            return false;

        try
        {
            var json   = File.ReadAllText(sourcePath, Encoding.UTF8);
            var legacy = JsonSerializer.Deserialize<LegacyLauncherSettingsV3>(json, JSONOptions);
            if (legacy == null)
                return false;

            settings = LegacySettingsMigrator.Migrate(legacy, paths.RoamingPath);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "读取历史启动器配置失败: {ConfigPath}", sourcePath);
            return false;
        }
    }

    private LauncherSettings Normalize
    (
        LauncherSettings settings
    )
    {
        settings.Game.PatchPath = AppPaths.ResolvePatchPath(settings.Game.PatchPath, paths.RoamingPath);
        return settings;
    }

    private static LauncherSettings CreateDefault
    (
        AppPaths paths
    ) =>
        new()
        {
            SchemaVersion = LauncherSettings.CURRENT_SCHEMA_VERSION,
            Game = new()
            {
                PatchPath = paths.PatchPath
            }
        };

    private static void MoveBrokenConfig
    (
        string configPath
    )
    {
        if (!File.Exists(configPath))
            return;

        try
        {
            var brokenPath = $"{configPath}.broken-{DateTime.Now:yyyyMMddHHmmssfff}";
            File.Move(configPath, brokenPath);
            Log.Warning("已隔离损坏配置文件: {BrokenPath}", brokenPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "隔离损坏配置文件失败: {ConfigPath}", configPath);
        }
    }

    private static void TryDeleteTempFile
    (
        string tempPath
    )
    {
        try
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch
        {
            // ignored
        }
    }

    private static JsonSerializerOptions CreateJSONOptions()
    {
        var options = new JsonSerializerOptions
        {
            IncludeFields               = true,
            PropertyNameCaseInsensitive = true,
            WriteIndented               = true
        };

        options.Converters.Add(new DirectoryInfoJsonConverter());
        return options;
    }
}
