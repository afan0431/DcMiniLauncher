using XIVLauncher.Accounts;
using XIVLauncher.Accounts.Cred;
using XIVLauncher.Accounts.DeviceProfiles;
using XIVLauncher.Core;
using XIVLauncher.Game;

namespace XIVLauncher.CatHost;

/// <summary>
///     账号库的三个服务（账号、凭据、设备信息）合在一起, 上号与守护的代码只拿这一个对象
/// </summary>
public sealed class CatAccounts(IAccountService accounts, ICredentialService credentials, IDeviceProfileService deviceProfiles)
{
    /// <summary>账号服务</summary>
    public IAccountService Service { get; } = accounts;

    /// <summary>凭据服务</summary>
    public ICredentialService Credentials { get; } = credentials;

    /// <summary>设备信息服务</summary>
    public IDeviceProfileService DeviceProfiles { get; } = deviceProfiles;

    /// <summary>
    ///     按指定的数据目录组装一套账号库服务并加载（无界面进程与测试用; 界面版用依赖容器里的那一套）
    /// </summary>
    /// <param name="settings">当前账号的存取</param>
    /// <param name="paths">数据目录</param>
    public static CatAccounts Open(IAccountSettingsStore settings, AppPaths paths)
    {
        var repository     = new AccountRepository(paths);
        var credentials    = new CredentialService(paths);
        var deviceProfiles = new DeviceProfileService(paths, repository);
        var accounts       = new AccountService(settings, paths, repository, credentials, deviceProfiles);

        accounts.Load();
        return new CatAccounts(accounts, credentials, deviceProfiles);
    }

    /// <summary>本进程已加载的账号</summary>
    public IReadOnlyList<XIVAccount> Accounts => Service.Accounts;

    /// <summary>当前账号</summary>
    public XIVAccount? CurrentAccount
    {
        get => Service.CurrentAccount;
        set => Service.CurrentAccount = value;
    }

    /// <summary>当前的凭据加密方式</summary>
    public CredType CurrentCredType => Credentials.CurrentCredType;

    /// <summary>当前的凭据加密实现</summary>
    public ICredProvider CredProvider => Credentials.CredProvider;

    /// <summary>按账号名与渠道找账号</summary>
    public XIVAccount? FindAccount(string? userName, XIVAccountType accountType) =>
        Service.FindAccount(userName, accountType);

    /// <summary>加入账号（已有同一个号时更新它）并写库</summary>
    public void AddAccount(XIVAccount account) =>
        Service.AddAccount(account);

    /// <summary>把一个账号写入数据库, 只写本进程改动过的列</summary>
    public void Save(XIVAccount account) =>
        Service.Save(account);

    /// <summary>保存本进程已加载的全部账号</summary>
    public void Save() =>
        Service.Save();

    /// <summary>从数据库重新读取这个账号, 本进程没改动的列采用数据库里的最新值</summary>
    public void RefreshFromDatabase(XIVAccount? account) =>
        Service.RefreshFromDatabase(account);

    /// <summary>数据库里当前全部账号行的副本, 含别的进程写入、本进程还没加载的</summary>
    public IReadOnlyList<XIVAccount> ReadStoredAccounts() =>
        Service.ReadStoredAccounts();

    /// <summary>按配置的加密方式初始化凭据加密</summary>
    public Task<CredTypeApplyResult> InitializeCredProviderAsync(CredType? requestedType) =>
        Service.InitializeCredProviderAsync(requestedType);

    /// <summary>换一种凭据加密方式, 已存的凭据全部重新加密</summary>
    public Task<CredTypeApplyResult> ChangeCredTypeAsync(CredType requestedType) =>
        Service.ChangeCredTypeAsync(requestedType);

    /// <summary>加密</summary>
    public Task<string?> Encrypt(string? text) =>
        Credentials.Encrypt(text);

    /// <summary>解密</summary>
    public Task<string?> Decrypt(string? text) =>
        Credentials.Decrypt(text);

    /// <summary>这个账号存着的凭据是否解不开</summary>
    public bool HasUnavailableSecrets(XIVAccount? account) =>
        Credentials.HasUnavailableSecrets(account);

    /// <summary>这个账号该用的设备信息（必要时生成并保存）</summary>
    public ResolvedDeviceProfile ResolveDeviceProfile(XIVAccount account) =>
        Service.ResolveDeviceProfile(account);

    /// <summary>按账号名与渠道取该用的设备信息; 没有这个账号时是共享设备</summary>
    public ResolvedDeviceProfile ResolveDeviceProfile(string? userName, XIVAccountType accountType) =>
        Service.ResolveDeviceProfile(userName, accountType);

    /// <summary>共享设备预设</summary>
    public DeviceProfilePreset GetSharedDeviceProfilePreset() =>
        DeviceProfiles.GetSharedPreset();

    /// <summary>按编号找设备预设</summary>
    public DeviceProfilePreset? FindDeviceProfilePreset(string? presetID) =>
        DeviceProfiles.FindPreset(presetID);
}
