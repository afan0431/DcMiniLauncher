using System.Text.Json.Serialization;
using XIVLauncher.Core;
using XIVLauncher.Game;

namespace XIVLauncher.Settings;

public sealed class GameSettings
{
    /// <summary>盛趣游戏安装路径</summary>
    public DirectoryInfo? GamePath { get; set; }

    /// <summary>WeGame 游戏安装路径</summary>
    public DirectoryInfo? WeGamePath { get; set; }

    /// <summary>
    ///     国际服（Square Enix, Windows 版）游戏安装路径: 含 boot 和 game 两个文件夹的那一层。
    ///     只给无界面启动用; 没设置时国际服上号报「游戏目录无效」, 不影响国服。
    /// </summary>
    public DirectoryInfo? InternationalGamePath { get; set; }

    /// <summary>
    ///     国际服客户端语言, 缺省英语。界面上暂时没有入口, 要改就改配置文件里的这一项:
    ///     填数字 0（日）/ 1（英）/ 2（德）/ 3（法）, 或填语言名 Japanese / English / German / French。
    ///     填了别的（别的数字、别的文字、null）按英语, 不会影响这份配置里的其它项（见 <see cref="ClientLanguageJsonConverter" />）。
    /// </summary>
    [JsonConverter(typeof(ClientLanguageJsonConverter))]
    public ClientLanguage InternationalLanguage
    {
        get => Enum.IsDefined(field) ? field : ClientLanguage.English;
        set => field = Enum.IsDefined(value) ? value : ClientLanguage.English;
    } = ClientLanguage.English;

    /// <summary>补丁文件存储路径</summary>
    public DirectoryInfo PatchPath { get; set; } = null!;

    /// <summary>附加启动参数</summary>
    public string AdditionalLaunchArgs { get; set; } = string.Empty;

    /// <summary>选中的服务器索引</summary>
    public int SelectedServer { get; set; }

    /// <summary>是否启用快速登录</summary>
    public bool FastLogin { get; set; } = true;

    /// <summary>是否加密启动参数 V2</summary>
    public bool EncryptArgumentsV2 { get; set; } = true;

    /// <summary>DPI 感知模式</summary>
    public DPIAwareness DPIAwareness { get; set; } = DPIAwareness.Aware;

    /// <summary>是否将非零退出码视为失败</summary>
    public bool TreatNonZeroExitCodeAsFailure { get; set; }

    /// <summary>游戏退出时是否关闭启动器</summary>
    public bool ExitLauncherWhenGameExit { get; set; }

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
}
