using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using XIVLauncher.Game;

namespace XIVLauncher.CatHost;

/// <summary>
///     无界面启动协议 dml-cat/1 的常量
/// </summary>
public static class CatProtocol
{
    /// <summary>协议版本</summary>
    public const string PROTOCOL_VERSION = "dml-cat/1";

    /// <summary>管道名前缀</summary>
    public const string PIPE_NAME_PREFIX = "cat-dml-";

    /// <summary>界面版交接通道的管道名前缀</summary>
    public const string UI_GUARD_PIPE_NAME_PREFIX = "dml-ui-guard-";

    /// <summary>崩溃对话框默认等待秒数: 游戏已退出而崩溃处理器还开着时, 等这么久没人选择就按不重启处理</summary>
    public const int DEFAULT_CRASH_DIALOG_TIMEOUT_SECONDS = 120;

    /// <summary>崩溃对话框等待秒数上限</summary>
    public const int MAX_CRASH_DIALOG_TIMEOUT_SECONDS = 3600;

    /// <summary>close 默认等游戏自己退出的秒数, 超时后结束进程</summary>
    public const int DEFAULT_CLOSE_TIMEOUT_SECONDS = 15;

    /// <summary>close 等待秒数上限</summary>
    public const int MAX_CLOSE_TIMEOUT_SECONDS = 300;

    /// <summary>JSON 序列化选项: camelCase、忽略 null、中文不转义</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
        Encoder                     = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    ///     时间格式: UTC ISO 8601, 精确到毫秒, 以 Z 结尾
    /// </summary>
    public static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    ///     管道名是否合法: cat-dml- 加 32 位十六进制
    /// </summary>
    public static bool IsValidPipeName(string? pipeName) =>
        pipeName is { Length: 40 } &&
        pipeName.StartsWith(PIPE_NAME_PREFIX, StringComparison.Ordinal) &&
        pipeName[PIPE_NAME_PREFIX.Length..].All(Uri.IsHexDigit);

    /// <summary>
    ///     界面版交接通道的管道名是否合法: dml-ui-guard- 加 32 位十六进制
    /// </summary>
    public static bool IsValidUiGuardPipeName(string? pipeName) =>
        pipeName is { Length: 45 } &&
        pipeName.StartsWith(UI_GUARD_PIPE_NAME_PREFIX, StringComparison.Ordinal) &&
        pipeName[UI_GUARD_PIPE_NAME_PREFIX.Length..].All(Uri.IsHexDigit);

    /// <summary>
    ///     令牌长度是否合法
    /// </summary>
    public static bool IsValidToken(string? token) =>
        token is { Length: >= 16 and <= 1024 };
}

/// <summary>启动阶段</summary>
public static class CatStages
{
    /// <summary>尚未收到 launch</summary>
    public const string IDLE = "idle";

    /// <summary>准备（账号、游戏目录、登录换票据、跨区会话）</summary>
    public const string PREPARING = "preparing";

    /// <summary>已在本机拉起 WeGame, 等员工在 WeGame 窗口里登录这个号; 登录完回到 <see cref="PREPARING" /></summary>
    public const string WAITING_WE_GAME_LOGIN = "waitingWeGameLogin";

    /// <summary>Dalamud 准备与更新</summary>
    public const string UPDATING_DALAMUD = "updatingDalamud";

    /// <summary>创建游戏进程</summary>
    public const string STARTING = "starting";

    /// <summary>等 Dalamud 注入落地</summary>
    public const string INJECTING = "injecting";

    /// <summary>挂 Minion</summary>
    public const string ATTACHING_MINION = "attachingMinion";

    /// <summary>挂 Minion 前排队: 本机另有游戏正在挂载 Minion（含 TensorCore 的第二次注入）, 排到后回到 <see cref="ATTACHING_MINION" /></summary>
    public const string MINION_QUEUED = "minionQueued";

    /// <summary>游戏运行中</summary>
    public const string RUNNING = "running";

    /// <summary>游戏已退出</summary>
    public const string EXITED = "exited";

    /// <summary>启动失败</summary>
    public const string FAILED = "failed";

    /// <summary>只登录（launch 带 authOnly）: 已登录成功并发了 launch.authorized, 没有起游戏</summary>
    public const string AUTHORIZED = "authorized";

    /// <summary>
    ///     这次 launch 是否已经结束（游戏已退出、启动失败、只登录已完成）
    /// </summary>
    public static bool IsFinished(string stage) =>
        stage is EXITED or FAILED or AUTHORIZED;

    /// <summary>自动进入角色: 正在从标题进入选角界面（在 <see cref="RUNNING" /> 之后）</summary>
    public const string ENTERING_LOBBY = "enteringLobby";

    /// <summary>自动进入角色: 角色在别的大区, 正在换大厅</summary>
    public const string SWITCHING_AREA = "switchingArea";

    /// <summary>自动进入角色: 停在选角界面等人选角色（game.characters 带 needsChoice）</summary>
    public const string AWAITING_CHARACTER_CHOICE = "awaitingCharacterChoice";

    /// <summary>自动进入角色: 已点角色, 正在进入游戏</summary>
    public const string ENTERING_WORLD = "enteringWorld";

    /// <summary>自动进入角色: 登录排队中（game.stage 带 queuePosition）</summary>
    public const string QUEUEING = "queueing";

    /// <summary>角色已进入游戏</summary>
    public const string IN_WORLD = "inWorld";

    /// <summary>parkAtCharaSelect: 角色正在登出、回选角界面</summary>
    public const string LEAVING_WORLD = "leavingWorld";

    /// <summary>parkAtCharaSelect 之后: 角色已登出、游戏停在选角界面, 照常守护, 等 enterCharacter 再进</summary>
    public const string AT_CHARA_SELECT = "atCharaSelect";

    /// <summary>
    ///     游戏进程是否在运行: <see cref="RUNNING" /> 以及它之后的自动进入角色各阶段
    /// </summary>
    public static bool IsGameRunning(string stage) =>
        stage is RUNNING or ENTERING_LOBBY or SWITCHING_AREA or AWAITING_CHARACTER_CHOICE or ENTERING_WORLD or QUEUEING or IN_WORLD
              or LEAVING_WORLD or AT_CHARA_SELECT;
}

/// <summary>game.autoEnterStopped 的 code: 自动进入角色停在了哪一类问题上（游戏不关, 交给人手动操作）</summary>
public static class CatAutoEnterStopCodes
{
    /// <summary>游戏内模块注入不了、连不上或命令失效（多半是游戏更新后模块要跟着更新）</summary>
    public const string MODULE_UNAVAILABLE = "moduleUnavailable";

    /// <summary>游戏里注着的是旧版模块, 不支持自动进入</summary>
    public const string MODULE_OUTDATED = "moduleOutdated";

    /// <summary>这个号在各大区都没有角色</summary>
    public const string NO_CHARACTER = "noCharacter";

    /// <summary>角色暂时不能登录（被锁定、要改名、缺资料片, 或客户端提示稍后再试）</summary>
    public const string CHARACTER_LOCKED = "characterLocked";

    /// <summary>大厅弹出了错误或提示框</summary>
    public const string LOBBY_ERROR = "lobbyError";

    /// <summary>大厅提示「无法开始游戏，剩余游戏时间不足。」（6012）: 框留在界面上, Cat 收到后暂停任务、关游戏、提醒客户充值</summary>
    public const string GAME_TIME_OUT = "gameTimeOut";

    /// <summary>某一步等够时间没有结果（message 里写明卡在哪一步）</summary>
    public const string TIMEOUT = "timeout";

    /// <summary>换到角色所在大区没有成功</summary>
    public const string SWITCH_AREA_FAILED = "switchAreaFailed";

    /// <summary>收到关闭请求, 没有做完</summary>
    public const string CANCELLED = "cancelled";

    /// <summary>选角列表里定不了要登录的角色。只在不等人选的编排（游戏内跨区后进世界）里出现, 不发给工作台</summary>
    public const string CHARACTER_NOT_FOUND = "characterNotFound";
}

/// <summary>失败码</summary>
public static class CatCodes
{
    /// <summary>没有可用凭证或凭证已失效, 需要重新授权</summary>
    public const string AUTHORIZATION_REQUIRED = "authorizationRequired";

    /// <summary>游戏目录无效</summary>
    public const string INVALID_GAME_PATH = "invalidGamePath";

    /// <summary>游戏需要打补丁</summary>
    public const string GAME_UPDATE_REQUIRED = "gameUpdateRequired";

    /// <summary>Dalamud 不可用</summary>
    public const string DALAMUD_UNAVAILABLE = "dalamudUnavailable";

    /// <summary>Minion 未配置: 本机找不到 Minion 安装目录, 或 launch 没带卡号、论坛账号、论坛密码</summary>
    public const string MINION_NOT_CONFIGURED = "minionNotConfigured";

    /// <summary>其它启动失败</summary>
    public const string LAUNCH_FAILED = "launchFailed";

    /// <summary>本进程已接受过 launch</summary>
    public const string ALREADY_LAUNCHED = "alreadyLaunched";

    /// <summary>当前没有运行中的游戏</summary>
    public const string NOT_RUNNING = "notRunning";

    /// <summary>Minion 挂载失败（游戏已在运行）</summary>
    public const string ATTACH_FAILED = "attachFailed";

    /// <summary>本机 Minion 的 Profiler 配置文件（LuaMods\Profiler\Settings.lua）读不出, 没有挂（只在 Minion 结果里报）</summary>
    public const string MINION_SETTINGS_UNREADABLE = "minionSettingsUnreadable";

    /// <summary>launch 指定的 Minion 配置在本机 Profiler 里没有, 没有挂（只在 Minion 结果里报）</summary>
    public const string MINION_PROFILE_NOT_FOUND = "minionProfileNotFound";

    /// <summary>参数无效</summary>
    public const string INVALID_PARAMS = "invalidParams";

    /// <summary>连不上盛趣登录服务器或网络出错, 可直接重试, 不需要客户</summary>
    public const string NETWORK_ERROR = "networkError";

    /// <summary>盛趣要求客户验证（安全手机短信 / 叨鱼扫码等风控）</summary>
    public const string RISK_CONTROL = "riskControl";

    /// <summary>启动途中收到 close, 没有起游戏</summary>
    public const string CANCELLED = "cancelled";

    /// <summary>上一次补注入还没结束</summary>
    public const string BUSY = "busy";

    /// <summary>这张卡已挂在当前游戏上, 没有重复挂; 或这张卡的这个编号已挂在本机别的游戏上, 没有挂</summary>
    public const string ALREADY_ATTACHED = "alreadyAttached";

    /// <summary>已收到 close, 不再接受 launch</summary>
    public const string CLOSING = "closing";

    /// <summary>已拉起 WeGame, 等够时间没有人登录（只在 launch 带 weGameLogin 时报）</summary>
    public const string WE_GAME_LOGIN_TIMEOUT = "weGameLoginTimeout";

    /// <summary>本机已有另一个号在等 WeGame 登录（只在 launch 带 weGameLogin 时报）</summary>
    public const string WE_GAME_LOGIN_BUSY = "weGameLoginBusy";

    /// <summary>在 WeGame 里登录的不是上号请求指的那个号, 没有保存（只在 launch 带 weGameLogin 时报）</summary>
    public const string WE_GAME_ACCOUNT_MISMATCH = "weGameAccountMismatch";

    /// <summary>账号库里有多个 WeGame 号的备注写着请求的号（launch 带 weGameLogin 时报; 不带时仍报 authorizationRequired）</summary>
    public const string WE_GAME_ACCOUNT_AMBIGUOUS = "weGameAccountAmbiguous";

    /// <summary>登录用的文件写不进游戏目录, 要用管理员身份打开一次界面版（只在 launch 带 weGameLogin 时报）</summary>
    public const string WE_GAME_SETUP_REQUIRED = "weGameSetupRequired";

    /// <summary>adopt: 没有这个游戏的守护记录, 或进程号与创建时间对不上（不是 DcMiniLauncher 起的, 或进程号已被复用）</summary>
    public const string GAME_NOT_FOUND = "gameNotFound";

    /// <summary>adopt: 这个游戏的守护者还活着, 不能两个进程同时守</summary>
    public const string ALREADY_GUARDED = "alreadyGuarded";

    /// <summary>这个启动器不支持该操作（如国际服、模拟启动器的 adopt）</summary>
    public const string UNSUPPORTED = "unsupported";

    /// <summary>setJob: 任务单不是给本实例的（schema 不认识、sessionId 与 operationId 不一致, 或还没有 launch / adopt）</summary>
    public const string JOB_MISMATCH = "jobMismatch";

    /// <summary>game.remoteHook: 截取模块没有注入或初始化成功（找不到模块、加载失败、管道建不起来、钩子没装上等）</summary>
    public const string REMOTE_HOOK_FAILED = "remoteHookFailed";

    /// <summary>game.remoteHook: 打不开游戏进程注入截取模块, 游戏可能以更高权限运行</summary>
    public const string REMOTE_TARGET_ELEVATED = "remoteTargetElevated";
}

/// <summary>game.exited 的 reason（不带 reason = 游戏自己退出或被外部结束）</summary>
public static class CatExitReasons
{
    /// <summary>按 close 请求关闭</summary>
    public const string CLOSED = "closed";

    /// <summary>崩溃对话框超时没人选择, 按不重启处理</summary>
    public const string CRASH_DIALOG_TIMEOUT = "crashDialogTimeout";

    /// <summary>崩溃后要求重启, 但重启失败（带 code / message）</summary>
    public const string RESTART_FAILED = "restartFailed";

    /// <summary>游戏起来后本进程内部出错, 不再守护（崩溃重启、跨区失效）, 等到游戏结束才发</summary>
    public const string GUARD_ERROR = "guardError";
}

/// <summary>代理类型</summary>
public static class CatAgentKinds
{
    /// <summary>Dalamud</summary>
    public const string DALAMUD = "dalamud";

    /// <summary>Minion</summary>
    public const string MINION = "minion";
}

/// <summary>launch 的 platform: 号是哪个渠道的（决定用账号库里哪种行、哪个游戏目录、怎么登录）</summary>
public static class CatPlatforms
{
    /// <summary>盛趣官服（缺省）</summary>
    public const string SHENGQU = "shengqu";

    /// <summary>WeGame 版国服: 用本机存下的 WeGame 登录信息; 没有可用的时, launch 带 weGameLogin 才会拉起 WeGame 等员工登录</summary>
    public const string WE_GAME = "weGame";

    /// <summary>国际服（Square Enix 账号, Windows 版）: 用 launch 带来的账号名和密码登录, 不用账号库</summary>
    public const string INTERNATIONAL = "international";

    /// <summary>
    ///     解析 platform: 没带（或为空白）按盛趣, 取值不分大小写; 不认识的取值返回 false
    /// </summary>
    public static bool TryParse(string? platform, out XIVAccountType accountType)
    {
        accountType = XIVAccountType.Sdo;

        if (string.IsNullOrWhiteSpace(platform))
            return true;

        var value = platform.Trim();

        if (string.Equals(value, SHENGQU, StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(value, WE_GAME, StringComparison.OrdinalIgnoreCase))
        {
            accountType = XIVAccountType.WeGame;
            return true;
        }

        return false;
    }

    /// <summary>
    ///     渠道在日志和消息里的叫法
    /// </summary>
    public static string DisplayName(XIVAccountType accountType) =>
        accountType == XIVAccountType.WeGame ? "WeGame" : "盛趣";

    /// <summary>
    ///     解析 platform（含国际服）: 国服两个渠道的判定沿用 <see cref="TryParse(string?, out XIVAccountType)" />, 另认 international;
    ///     不认识的取值返回 false
    /// </summary>
    public static bool TryParsePlatform(string? platform, out CatPlatform channel)
    {
        channel = CatPlatform.Shengqu;

        if (TryParse(platform, out var accountType))
        {
            channel = accountType == XIVAccountType.WeGame ? CatPlatform.WeGame : CatPlatform.Shengqu;
            return true;
        }

        if (string.Equals(platform!.Trim(), INTERNATIONAL, StringComparison.OrdinalIgnoreCase))
        {
            channel = CatPlatform.International;
            return true;
        }

        return false;
    }

    /// <summary>
    ///     渠道在日志和消息里的叫法（国服两个渠道与 <see cref="DisplayName(XIVAccountType)" /> 相同）
    /// </summary>
    public static string DisplayName(CatPlatform channel) =>
        channel switch
        {
            CatPlatform.International => "国际服",
            CatPlatform.WeGame        => DisplayName(XIVAccountType.WeGame),
            _                         => DisplayName(XIVAccountType.Sdo)
        };
}

/// <summary>
///     launch 的渠道。国际服不进 <see cref="XIVAccountType" />: 那个枚举是国服账号库、登录方式、设置共用的, 加成员会波及界面版
/// </summary>
public enum CatPlatform
{
    /// <summary>盛趣官服</summary>
    Shengqu,

    /// <summary>WeGame 版国服</summary>
    WeGame,

    /// <summary>国际服</summary>
    International
}

/// <summary>stdin 第一行握手</summary>
public sealed record CatBootstrap(string PipeName, string Token);

/// <summary>hello 参数</summary>
public sealed record CatHelloParams(string? Token);

/// <summary>hello 返回</summary>
public sealed record CatHelloResult(string ProtocolVersion, string LauncherVersion);

/// <summary>
///     launch 里的 Minion 参数: cardFingerprint = 卡指纹; variant = cn / global; keycode = 卡号;
///     uid = 这张卡在这个 variant 下的 Minion 编号（-uid, 32 位十六进制）; forumId / forumPassword = Minion 论坛账号与密码;
///     profile = 进世界时用的 Profiler 配置名（null = 照本机主目录当前开关）; ensureMods = 无论配置如何都要打开的插件（如 Afan）。
///     profile / ensureMods 只有带 <see cref="CatMinionProfiles" /> 的版本才照做
/// </summary>
public sealed record CatMinionParams
(
    string?   CardFingerprint,
    string?   Variant,
    string?   Keycode       = null,
    string?   Uid           = null,
    string?   ForumId       = null,
    string?   ForumPassword = null,
    string?   Profile       = null,
    string[]? EnsureMods    = null
)
{
    /// <summary>
    ///     record 自动生成的 ToString 会打印所有成员, 这里只打印指纹、variant 与配置, 卡号、编号、论坛账号和密码都不打印
    /// </summary>
    public override string ToString() =>
        $"CatMinionParams {{ CardFingerprint = {CardFingerprint}, Variant = {Variant}, Keycode = ***, Uid = ***, ForumId = ***, ForumPassword = ***, Profile = {Profile}, EnsureMods = {(EnsureMods == null ? "" : string.Join(",", EnsureMods))} }}";
}

/// <summary>
///     launch 里的目标角色: name = 角色名, homeWorld = 原始服务器（Cat 的服务器枚举名, 如 LaNuoXiYa; 也认中文名）; 都可以不带
/// </summary>
public sealed record CatCharacterParams(string? Name, string? HomeWorld);

/// <summary>selectCharacter 参数: contentId = game.characters 里那个角色的 contentId（字符串）</summary>
public sealed record CatSelectCharacterParams(string? ContentId);

/// <summary>
///     选角列表里的一个角色（game.characters / game.character 的载荷）。
///     homeWorld / currentWorld 是游戏内部的服务器代号（如 LaNuoXiYa）, homeWorldName / currentWorldName 是中文名（查不到时不带）;
///     travelling = 超域中（人在别的大区）; loginable = 没有被锁定、要改名、缺资料片这类不能登录的标记
/// </summary>
public sealed record CatCharacterInfo
(
    string  ContentId,
    string  Name,
    string  HomeWorld,
    string  CurrentWorld,
    string? HomeWorldName,
    string? CurrentWorldName,
    bool    Travelling,
    bool    Loginable
);

/// <summary>name = 插件的 InternalName; repo = 它的 pluginmaster 地址（https）</summary>
public sealed record CatDalamudPluginParams(string? Name, string? Repo);

/// <summary>
///     launch 的 remoteHook: DllPath = 截取模块完整路径; PipeName = 不带进程号的管道名（<c>\\.\pipe\cat-remote-&lt;32 位十六进制&gt;</c>）; Token = 管道认证令牌
/// </summary>
public sealed record CatRemoteHookParams
(
    string DllPath,
    string PipeName,
    string Token
)
{
    /// <summary>不把管道认证令牌写入日志</summary>
    public override string ToString() => $"CatRemoteHookParams {{ DllPath = {DllPath}, PipeName = {PipeName}, Token = *** }}";
}

/// <summary>
///     launch 参数;
///     platform = 渠道, 见 <see cref="CatPlatforms" />, 不带按盛趣;
///     password = 国际服的 Square Enix 账号密码（国际服必填, 其它渠道带了也不用）;
///     weGameLogin = WeGame 号在本机没有可用的登录信息时, 拉起 WeGame 等员工在窗口里登录（只能用于 weGame 渠道, 不带按 false）;
///     weGameScan = 等 WeGame 登录时自动把登录窗口切到哪种扫码页, 见 <see cref="CatWeGameScans" />（只能和 weGameLogin 一起用, 不带 = 不切换）;
///     character = 要登录的角色（可不带）; autoEnter = 游戏起来后自动经标题、选角进入游戏（不带按 false, 国际服忽略）;
///     weGameToken / weGameAccountId = 工作台下发的这个号的 WeGame 登录信息与 WeGame 用户号（只能用于 weGame 渠道, 两个要么都带要么都不带, 用户号全为数字）,
///     本机账号库没有这个号或存的不同时先写进账号库再登录, 见 <see cref="CatWeGameTokenHandoff" />;
///     authOnly = 只登录: 登录成功即发 launch.authorized 结束, 不取票据、不起游戏（只能用于 weGame 渠道, 不带按 false）, 见 <see cref="CatWeGameAuthOnly" />;
///     remoteHook = 远程截取模块的路径、不带进程号的管道名与令牌, 游戏进程一创建就注入, 见 <see cref="CatRemoteHook" />（不带 = 不注入）;
///     dalamudPlugins = 起游戏前装成仓库最新版并在默认合集里开着的卫月插件（只在 dalamud 为 true 时用）, 见 <see cref="XIVLauncher.Dalamud.DalamudPluginEnsurer" />;
///     formerAccountNames = 这个号以前上号用过的账号名（工作台里改过账号; 只对 weGame 渠道有用, 其它渠道带了不用）, 客户登录的 WeGame 号在账号库里备注还写着旧号时跟着改成现在的;
///     catAccountId = 这个号在 Cat 里的客户游戏账号编号（只对 weGame 渠道有用, 不是编号的写法当没带）, 按它认账号库里的 WeGame 号
/// </summary>
public sealed record CatLaunchParams
(
    string?          OperationId,
    string?          AccountName,
    bool             Dalamud,
    CatMinionParams? Minion,
    int?             CrashDialogTimeoutSeconds = null,
    string?          Platform                  = null,
    string?          Password                  = null,
    bool?            WeGameLogin               = null,
    string?          WeGameScan                = null,
    CatCharacterParams? Character              = null,
    bool?            AutoEnter                 = null,
    string?          WeGameToken               = null,
    string?          WeGameAccountId           = null,
    bool?            AuthOnly                  = null,
    CatRemoteHookParams? RemoteHook            = null,
    CatDalamudPluginParams[]? DalamudPlugins   = null,
    string?[]?       FormerAccountNames        = null,
    string?          CatAccountId              = null
)
{
    /// <summary>
    ///     record 自动生成的 ToString 会打印所有成员, 这里改成不带密码和 WeGame 登录信息, 免得哪天被写进日志
    /// </summary>
    public override string ToString() =>
        $"CatLaunchParams {{ OperationId = {OperationId}, AccountName = {AccountName}, Dalamud = {Dalamud}, Minion = {Minion}, " +
        $"CrashDialogTimeoutSeconds = {CrashDialogTimeoutSeconds}, Platform = {Platform}, Password = {(Password == null ? "(无)" : "***")}, " +
        $"WeGameLogin = {WeGameLogin}, WeGameScan = {WeGameScan}, Character = {Character}, AutoEnter = {AutoEnter}, " +
        $"WeGameToken = {(WeGameToken == null ? "(无)" : "***")}, WeGameAccountId = {WeGameAccountId}, AuthOnly = {AuthOnly}, " +
        $"RemoteHook = {(RemoteHook == null ? "(无)" : "***")}, FormerAccountNames = {(FormerAccountNames == null ? "(无)" : string.Join(",", FormerAccountNames))}, CatAccountId = {CatAccountId} }}";
}

/// <summary>
///     不该出现在日志里的值（国际服密码）: ToString 恒为 ***, 取原文必须显式调 <see cref="Reveal" />
/// </summary>
public sealed class CatSecret(string value) : IEquatable<CatSecret>
{
    private readonly string value = value ?? throw new ArgumentNullException(nameof(value));

    /// <summary>取原文; 只在真正要用的地方调, 不要把结果写进日志、事件或文件</summary>
    public string Reveal() => value;

    /// <inheritdoc />
    public bool Equals(CatSecret? other) =>
        other != null && string.Equals(value, other.value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as CatSecret);

    /// <inheritdoc />
    public override int GetHashCode() => 0;

    /// <inheritdoc />
    public override string ToString() => "***";
}

/// <summary>
///     adopt 参数: 接管一个在跑的游戏（原守护进程已不在）。游戏怎么起的、账号、端口等全从守护记录里读;
///     minion 只在之后崩溃重开、要重新挂 Minion 时用（卡密不落盘, 只能由外壳再给一次）;
///     remoteHook 同 launch 的那个, 只在之后崩溃重开、要给新游戏进程注入截取模块时用（令牌不落盘, 只能由外壳再给一次）, 正在跑的游戏不动
/// </summary>
public sealed record CatAdoptParams
(
    string?          OperationId,
    int?             Pid,
    string?          ProcessStartedAt,
    int?             CrashDialogTimeoutSeconds = null,
    CatMinionParams? Minion                    = null,
    CatRemoteHookParams? RemoteHook            = null
);

/// <summary>
///     handoff（交接停止）: 不带参数。外壳按类型名探测启动器支不支持交接停止（同版起 --cat-self-update 也用退出码报结果）
/// </summary>
public static class CatHandOff
{
    /// <summary>方法名</summary>
    public const string METHOD = "handoff";

    /// <summary>交接成功后发的事件, 载荷 { operationId, pid, processStartedAt }; 之后进程以 <see cref="CatHostRuntime.EXIT_HANDED_OFF" /> 退出</summary>
    public const string EVENT = "game.handedOff";
}

/// <summary>
///     parkAtCharaSelect / enterCharacter（停在选角界面再接着进）: 下号不关游戏, 角色登出停在选角界面, 之后同一个号再从选角界面进角色。
///     不停在标题界面: 标题界面停久了登录不进去。外壳按类型名探测启动器支不支持。
///     两个方法都立即返回是否接受, 进度经 game.stage 报（leavingWorld → atCharaSelect; 进角色同自动进入角色的各阶段）,
///     没做成经 game.autoEnterStopped 报。
/// </summary>
public static class CatParkCharaSelect
{
    /// <summary>登出停在选角界面: 不带参数</summary>
    public const string PARK_METHOD = "parkAtCharaSelect";

    /// <summary>从选角界面进角色: 参数见 <see cref="CatEnterCharacterParams" /></summary>
    public const string ENTER_METHOD = "enterCharacter";
}

/// <summary>enterCharacter 参数: 要进的角色名与原服务器; 都不给就进上一次进过的那个角色</summary>
public sealed record CatEnterCharacterParams(string? Name, string? HomeWorld);

/// <summary>setJob 参数: job = 服务器生成的 cat-job/1 任务单, 原样转交 Afan</summary>
public sealed record CatSetJobParams(JsonElement? Job);

/// <summary>setJob 返回; stale = revision 不比已有的新, 没有替换</summary>
public sealed record CatSetJobResult(bool Accepted, bool? Stale = null, string? Code = null, string? Message = null)
{
    /// <summary>已接受并替换</summary>
    public static CatSetJobResult Ok() => new(true);

    /// <summary>已接受但没替换（revision 不比已有的新）</summary>
    public static CatSetJobResult StaleOk() => new(true, true);

    /// <summary>未接受</summary>
    public static CatSetJobResult Rejected(string code, string message) => new(false, null, code, message);
}

/// <summary>inject 参数; force = 已挂着也重新挂 Minion</summary>
public sealed record CatInjectParams(bool? Dalamud, bool? Minion, bool? Force = null);

/// <summary>close 参数; timeoutSeconds = 请求游戏自己退出后等待的秒数, 超时结束进程</summary>
public sealed record CatCloseParams(int? TimeoutSeconds);

/// <summary>launch / inject 返回</summary>
public sealed record CatAcceptResult(bool Accepted, string? Code = null, string? Message = null)
{
    /// <summary>已接受</summary>
    public static CatAcceptResult Ok() => new(true);

    /// <summary>未接受</summary>
    public static CatAcceptResult Rejected(string code, string message) => new(false, code, message);
}

/// <summary>status 返回</summary>
public sealed record CatStatusResult
(
    string          Stage,
    int?            Pid,
    string?         ProcessStartedAt,
    bool?           Dalamud,
    bool?           Minion
);

/// <summary>JSON-RPC 方法错误, 回给调用方</summary>
public sealed class CatRpcException(int code, string message) : Exception(message)
{
    /// <summary>JSON-RPC 错误码</summary>
    public int Code { get; } = code;

    /// <summary>方法不存在</summary>
    public const int METHOD_NOT_FOUND = -32601;

    /// <summary>参数无效</summary>
    public const int INVALID_PARAMS = -32602;

    /// <summary>内部错误</summary>
    public const int INTERNAL_ERROR = -32603;
}
