namespace XIVLauncher.Settings;

/// <summary>
///     Minion 注入配置
/// </summary>
public sealed class MinionSettings
{
    /// <summary>本次启动是否在游戏起来后挂 MinionLauncher（启动页每次现选）</summary>
    public bool AttachEnabled { get; set; }

    /// <summary>本次启动使用的 Minion 分组，读自 Minion 的 Settings\Accounts.json（启动页每次现选; 本机没有 Cat 工作台的卡文件时用）</summary>
    public string? Group { get; set; }

    /// <summary>本次启动使用的 Minion 账号，存 Accounts.json 里的 UID（一个分组下可能有多个账号，启动页每次现选）</summary>
    public string? AccountUid { get; set; }

    /// <summary>本次启动使用的 Cat 工作台卡的指纹（启动页每次现选; 本机有 Cat 工作台的卡文件时用）</summary>
    public string? CardFingerprint { get; set; }

    /// <summary>
    ///     游戏窗口出现后, 等多久再挂 MinionLauncher（毫秒）。
    ///     Dalamud 是随进程创建注入的（entrypoint），Minion 只能事后 attach，两个都开时必须排在 Dalamud 之后，
    ///     故实际等待还会取 Dalamud 注入延迟 + 一段间隔的较大者，见 <c>MinionAttacher</c>。
    /// </summary>
    public decimal AttachDelayMS { get; set; } = 5000;

    /// <summary>Minion 安装目录，空则自动查找</summary>
    public string? InstallPath { get; set; }

    /// <summary>
    ///     Cat 上号挂 Minion 时是否给每个游戏组装自己的客户端目录（<c>X:\MINI-clients\…</c>）, 默认开。
    ///     关掉后照旧直接挂主目录, 上号指定的配置不生效; 同机挂载排队照旧
    /// </summary>
    public bool ClientDirEnabled { get; set; } = true;

    /// <summary>
    ///     Minion 账号密码，明文 —— MinionLauncher 的 <c>-minionpass</c> 只接受明文，
    ///     传 Accounts.json 里加密的 KeyPassword 会注入成功但 bot 不运行。
    ///     只在本机没有 Cat 工作台的卡文件时使用（配置一次）
    /// </summary>
    public string? Password { get; set; }

    /// <summary>Minion 论坛账号，对应 <c>-minionid</c>，不在 Accounts.json 里。只在本机没有 Cat 工作台的卡文件时使用（配置一次）</summary>
    public string? Id { get; set; }
}
