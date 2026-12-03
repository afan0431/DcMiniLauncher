using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using XIVLauncher.Account;
using XIVLauncher.Account.Cred;
using XIVLauncher.Common;
using XIVLauncher.Common.Game;
using XIVLauncher.CompanionApp;
using XIVLauncher.Dalamud;
using XIVLauncher.Login.Models;
using XIVLauncher.Settings.Converters;
using XIVLauncher.Xaml;

namespace XIVLauncher.Settings;

/// <summary>
///     启动器配置 V3 版本
/// </summary>
public sealed class LauncherSettingsV3 : IAccountSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions    = CreateJsonOptions();
    private static readonly UTF8Encoding          Utf8WithoutBom = new(false);

    private string? configPath;
    private bool    suppressSave = true;
    private int     batchUpdateDepth;
    private bool    hasPendingSave;

    #region 游戏路径配置

    /// <summary>
    ///     盛趣游戏安装路径
    /// </summary>
    public DirectoryInfo? GamePath
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     WeGame 游戏安装路径
    /// </summary>
    public DirectoryInfo? WeGamePath
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     国际服（Square Enix, Windows 版）游戏安装路径: 含 boot 和 game 两个文件夹的那一层。
    ///     只给无界面启动用; 没设置时国际服上号报「游戏目录无效」, 不影响国服。
    /// </summary>
    public DirectoryInfo? InternationalGamePath
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     国际服客户端语言, 缺省英语。界面上暂时没有入口, 要改就改配置文件里的这一项:
    ///     填数字 0（日）/ 1（英）/ 2（德）/ 3（法）, 或填语言名 Japanese / English / German / French。
    ///     填了别的（别的数字、别的文字、null）按英语, 不会影响这份配置里的其它项（见 <see cref="ClientLanguageJsonConverter" />）。
    /// </summary>
    [JsonConverter(typeof(ClientLanguageJsonConverter))]
    public ClientLanguage InternationalLanguage
    {
        get => Enum.IsDefined(field) ? field : ClientLanguage.English;
        set => Set(ref field, Enum.IsDefined(value) ? value : ClientLanguage.English);
    } = ClientLanguage.English;

    /// <summary>
    ///     补丁文件存储路径
    /// </summary>
    public DirectoryInfo PatchPath
    {
        get;
        set => Set(ref field, value);
    } = null!;

    #endregion

    #region 游戏启动配置

    /// <summary>
    ///     附加启动参数
    /// </summary>
    public string AdditionalLaunchArgs
    {
        get;
        set => Set(ref field, value);
    } = string.Empty;

    /// <summary>
    ///     选中的登录方式
    /// </summary>
    public LoginType SelectedLoginType
    {
        get;
        set => Set(ref field, value);
    } = LoginType.Slide;

    /// <summary>
    ///     选中的服务器索引
    /// </summary>
    public int SelectedServer
    {
        get;
        set => Set(ref field, value);
    } = 0;

    /// <summary>
    ///     是否启用快速登录
    /// </summary>
    public bool FastLogin
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    ///     打开启动器时是否自动登录上次的账号。每次登录盛趣都会换发凭证, 号可能正在别的电脑上挂着, 所以默认不开
    /// </summary>
    public bool AutoLoginToLastAccount
    {
        get;
        set => Set(ref field, value);
    }

    public DirectoryInfo? GetGamePath
    (
        XIVAccountType accountType
    ) =>
        accountType switch
        {
            XIVAccountType.Sdo    => GamePath,
            XIVAccountType.WeGame => WeGamePath,
            _                     => throw new ArgumentOutOfRangeException(nameof(accountType), accountType, "未知账号类型")
        };

    /// <summary>
    ///     是否加密启动参数 V2
    /// </summary>
    public bool EncryptArgumentsV2
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    ///     DPI 感知模式
    /// </summary>
    public DPIAwareness DPIAwareness
    {
        get;
        set => Set(ref field, value);
    } = DPIAwareness.Aware;

    /// <summary>
    ///     是否将非零退出码视为失败
    /// </summary>
    public bool TreatNonZeroExitCodeAsFailure
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     游戏退出时是否关闭启动器
    /// </summary>
    public bool ExitLauncherWhenGameExit
    {
        get;
        set => Set(ref field, value);
    }

    #endregion

    #region Dalamud 插件配置

    /// <summary>
    ///     是否启用 Dalamud 插件系统
    /// </summary>
    public bool DalamudEnabled
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    ///     Dalamud 加载方式
    /// </summary>
    public DalamudLoadMethod DalamudLoadMethod
    {
        get => field == DalamudLoadMethod.DllInject ?
                   DalamudLoadMethod.EntryPoint :
                   field;
        set => Set
        (
            ref field,
            value == DalamudLoadMethod.DllInject ?
                DalamudLoadMethod.EntryPoint :
                value
        );
    } = DalamudLoadMethod.EntryPoint;

    /// <summary>
    ///     Dalamud 注入延迟（毫秒）
    /// </summary>
    public decimal DalamudInjectionDelayMS
    {
        get;
        set => Set(ref field, value);
    } = 0;

    /// <summary>
    ///     是否启用手动注入自动注入
    /// </summary>
    public bool ManualInjectAutoInjectEnabled
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     手动注入延迟（毫秒）
    /// </summary>
    public decimal ManualInjectDelayMs
    {
        get;
        set => Set(ref field, value);
    } = 0;

    #endregion

    #region 插件/扩展配置

    /// <summary>
    ///     启动时附加的程序列表
    /// </summary>
    public List<CompanionAppEntry> CompanionAppList
    {
        get;
        set
        {
            value = [.. value.Where(x => !string.IsNullOrEmpty(x.CompanionApp.FilePath))];
            Set(ref field, value);
        }
    } = [];

    public List<CompanionAppEntry>? AddonList
    {
        get => null;
        set
        {
            if (value == null || value.Count == 0)
                return;

            CompanionAppList = value;
        }
    }

    /// <summary>
    ///     是否已提示过 GShade DXGI 问题
    /// </summary>
    public bool HasComplainedAboutGShadeDXGI
    {
        get;
        set => Set(ref field, value);
    }

    #endregion

    #region Minion 注入配置

    /// <summary>
    ///     本次启动是否在游戏起来后挂 MinionLauncher（启动页每次现选）
    /// </summary>
    public bool MinionAttachEnabled
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     本次启动使用的 Minion 分组，读自 Minion 的 Settings\Accounts.json（启动页每次现选; 本机没有 Cat 工作台的卡文件时用）
    /// </summary>
    public string? MinionGroup
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     本次启动使用的 Minion 账号，存 Accounts.json 里的 UID（一个分组下可能有多个账号，启动页每次现选）
    /// </summary>
    public string? MinionAccountUid
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     本次启动使用的 Cat 工作台卡的指纹（启动页每次现选; 本机有 Cat 工作台的卡文件时用）
    /// </summary>
    public string? MinionCardFingerprint
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     游戏窗口出现后, 等多久再挂 MinionLauncher（毫秒）。
    ///     Dalamud 是随进程创建注入的（entrypoint），Minion 只能事后 attach，两个都开时必须排在 Dalamud 之后，
    ///     故实际等待还会取 <see cref="DalamudInjectionDelayMS" /> + 一段间隔的较大者，见 <c>MinionAttacher</c>。
    /// </summary>
    public decimal MinionAttachDelayMS
    {
        get;
        set => Set(ref field, value);
    } = 5000;

    /// <summary>
    ///     Minion 安装目录，空则自动查找（见 <see cref="Minion.MinionInstall.InstallPath" />）
    /// </summary>
    public string? MinionInstallPath
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     Cat 上号挂 Minion 时是否给每个游戏组装自己的客户端目录（<c>X:\MINI-clients\…</c>）, 默认开。
    ///     关掉后照旧直接挂主目录, 上号指定的配置不生效; 同机挂载排队照旧
    /// </summary>
    public bool MinionClientDirEnabled
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    ///     Minion 账号密码，明文 —— MinionLauncher 的 <c>-minionpass</c> 只接受明文，
    ///     传 Accounts.json 里加密的 KeyPassword 会注入成功但 bot 不运行。
    ///     只在本机没有 Cat 工作台的卡文件时使用（配置一次）
    /// </summary>
    public string? MinionPassword
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     Minion 论坛账号，对应 <c>-minionid</c>，不在 Accounts.json 里。只在本机没有 Cat 工作台的卡文件时使用（配置一次）
    /// </summary>
    public string? MinionId
    {
        get;
        set => Set(ref field, value);
    }

    #endregion

    #region 超域旅行配置

    /// <summary>
    ///     超域旅行完成后是否自动启动游戏
    /// </summary>
    public bool DCTravelAutoStartGameOnComplete
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>游戏内换大区: 失败时自动重试。默认值与 <see cref="InGame.InGameTravelSettings" /> 保持一致</summary>
    public bool InGameTravelAutoRetry
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>游戏内换大区: 目标繁忙时自动切换到同大区其他畅通服务器</summary>
    public bool InGameTravelAutoSwitchWorld
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>游戏内换大区: 最大重试次数</summary>
    public int InGameTravelMaxRetryCount
    {
        get;
        set => Set(ref field, value);
    } = 20;

    /// <summary>游戏内换大区: 重试间隔（秒）</summary>
    public int InGameTravelRetryDelaySeconds
    {
        get;
        set => Set(ref field, value);
    } = 60;

    #endregion

    #region 补丁更新配置

    /// <summary>
    ///     安装补丁前是否询问
    /// </summary>
    public bool AskBeforePatchInstall
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    ///     下载速度限制（字节/秒），0 表示无限制
    /// </summary>
    public long SpeedLimitBytes
    {
        get;
        set => Set(ref field, value);
    } = 0;

    /// <summary>
    ///     是否保留补丁文件
    /// </summary>
    public bool KeepPatches
    {
        get;
        set => Set(ref field, value);
    }

    #endregion

    #region 账户与安全配置

    /// <summary>
    ///     当前账户 ID
    /// </summary>
    public string CurrentAccountID
    {
        get;
        set => Set(ref field, value);
    } = string.Empty;

    /// <summary>
    ///     新登录是否需要设备档案设置
    /// </summary>
    public bool RequireDeviceProfileSetupForNewLogin
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     扫码登录前是否需要指定设备信息
    /// </summary>
    public bool RequireDeviceProfileSetupForQRCodeLogin
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     凭据存储类型
    /// </summary>
    public CredType CredType
    {
        get;
        set => Set(ref field, value);
    } = CredType.WindowsCredManager;

    #endregion

    #region 启动器界面配置

    /// <summary>
    ///     主窗口位置和状态
    /// </summary>
    public PreserveWindowPosition.WindowPlacement? MainWindowPlacement
    {
        get;
        set => Set(ref field, value);
    } = null;

    #endregion

    #region 高级/开发配置

    /// <summary>
    ///     版本升级级别
    /// </summary>
    public int VersionUpgradeLevel
    {
        get;
        set => Set(ref field, value);
    } = 0;

    /// <summary>
    ///     是否跳过更新检查
    /// </summary>
    public bool EnableSkipUpdate
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    ///     是否启用详细日志
    /// </summary>
    public bool EnableVerboseLog
    {
        get;
        set => Set(ref field, value);
    }

    #endregion

    /// <summary>
    ///     从指定路径加载配置
    /// </summary>
    public static LauncherSettingsV3 Load
    (
        string configPath
    )
    {
        if (TryLoadSettings(configPath, configPath, out var settings, out var configException))
            return settings;

        if (configException != null)
        {
            Log.Error(configException, "读取启动器配置失败: {ConfigPath}", configPath);

            var brokenPath = MoveBrokenConfig(configPath);
            if (!string.IsNullOrWhiteSpace(brokenPath))
                Log.Warning("已隔离损坏配置文件: {BrokenPath}", brokenPath);
        }

        if (configException == null)
            return CreateDetachedSettings(configPath);

        var backupPath = GetBackupPath(configPath);

        if (TryLoadSettings(backupPath, configPath, out settings, out var backupException))
        {
            Log.Warning("已从备份恢复启动器配置: {BackupPath}", backupPath);
            settings.Save();
            return settings;
        }

        if (backupException != null)
            Log.Error(backupException, "读取启动器配置备份失败: {BackupPath}", backupPath);

        return CreateDetachedSettings(configPath);
    }

    public void Update
    (
        Action<LauncherSettingsV3> updater
    )
    {
        ArgumentNullException.ThrowIfNull(updater);

        batchUpdateDepth++;
        var isCompleted = false;

        try
        {
            updater(this);
            isCompleted = true;
        }
        finally
        {
            batchUpdateDepth--;

            if (batchUpdateDepth == 0)
            {
                if (!isCompleted)
                    hasPendingSave = false;
                else if (hasPendingSave)
                    SaveCore();
            }
        }
    }

    /// <summary>
    ///     保存配置到文件
    /// </summary>
    public void Save()
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return;

        if (batchUpdateDepth > 0)
        {
            hasPendingSave = true;
            return;
        }

        SaveCore();
    }

    private void Attach
    (
        string path
    )
    {
        configPath   = path;
        suppressSave = false;
    }

    private bool Set<T>
    (
        ref T field,
        T     value
    )
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;

        if (!suppressSave)
            Save();

        return true;
    }

    private static LauncherSettingsV3 CreateDetachedSettings
    (
        string configPath
    )
    {
        var settings = new LauncherSettingsV3();
        settings.Attach(configPath);
        return settings;
    }

    private static string GetBackupPath
    (
        string configPath
    ) =>
        configPath + ".bak";

    private static bool TryLoadSettings
    (
        string                 sourcePath,
        string                 attachPath,
        out LauncherSettingsV3 settings,
        out Exception?         exception
    )
    {
        settings  = null!;
        exception = null;

        if (!File.Exists(sourcePath))
            return false;

        try
        {
            var json = File.ReadAllText(sourcePath, Encoding.UTF8);
            settings = JsonSerializer.Deserialize<LauncherSettingsV3>(json, JsonOptions) ?? new LauncherSettingsV3();
            var migrated = settings.MigrateWeGamePath();
            settings.Attach(attachPath);
            if (migrated)
                settings.Save();
            return true;
        }
        catch (Exception ex)
        {
            exception = ex;
            return false;
        }
    }

    private bool MigrateWeGamePath()
    {
        if (WeGamePath?.Parent is not { Parent: { } gameRoot } parent                       ||
            !string.Equals(parent.Name,     "sdo",      StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(WeGamePath.Name, "sdologin", StringComparison.OrdinalIgnoreCase))
            return false;

        WeGamePath = gameRoot;
        return true;
    }

    private static string? MoveBrokenConfig
    (
        string configPath
    )
    {
        if (!File.Exists(configPath))
            return null;

        try
        {
            var brokenPath = $"{configPath}.broken-{DateTime.Now:yyyyMMddHHmmssfff}";
            File.Move(configPath, brokenPath);
            return brokenPath;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "隔离损坏配置文件失败: {ConfigPath}", configPath);
            return null;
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

    private static JsonSerializerOptions CreateJsonOptions()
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

    private void SaveCore()
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return;

        var currentConfigPath = configPath;
        var directoryPath     = Path.GetDirectoryName(currentConfigPath);
        if (!string.IsNullOrWhiteSpace(directoryPath))
            Directory.CreateDirectory(directoryPath);

        var tempPath   = currentConfigPath + ".tmp";
        var backupPath = GetBackupPath(currentConfigPath);
        var json       = JsonSerializer.Serialize(this, JsonOptions);

        try
        {
            File.WriteAllText(tempPath, json, Utf8WithoutBom);

            if (File.Exists(currentConfigPath))
                File.Replace(tempPath, currentConfigPath, backupPath, true);
            else
                File.Move(tempPath, currentConfigPath);

            hasPendingSave = false;
        }
        catch
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
    }
}
