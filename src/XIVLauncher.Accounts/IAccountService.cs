using XIVLauncher.Accounts.Cred;
using XIVLauncher.Accounts.DeviceProfiles;
using XIVLauncher.Game;

namespace XIVLauncher.Accounts;

/// <summary>
///     账号集合管理与跨服务协调.
/// </summary>
public interface IAccountService
{
    event EventHandler? AccountsChanged;

    IReadOnlyList<XIVAccount> Accounts { get; }

    XIVAccount? CurrentAccount { get; set; }

    string CurrentAccountID { get; }

    bool HasCurrentAccountSelection { get; }

    void Load();

    void Save();

    void Save(XIVAccount account);

    /// <summary>
    ///     从数据库重新读取指定账号这一行, 本进程未改动的列采用数据库中的最新值.
    /// </summary>
    void RefreshFromDatabase(XIVAccount? account);

    /// <summary>
    ///     从数据库读出当前所有账号行的副本, 包含其它进程写入、本进程尚未加载的行, 不改动内存中的账号列表.
    /// </summary>
    IReadOnlyList<XIVAccount> ReadStoredAccounts();

    void MoveAccount(int from, int to);

    void AddAccount(XIVAccount account);

    void RemoveAccount(XIVAccount account);

    XIVAccount? FindAccount(string? userName, XIVAccountType accountType);

    void ClearCurrentAccount();

    Task<CredTypeApplyResult> InitializeCredProviderAsync(CredType? requestedType);

    Task<CredTypeApplyResult> ChangeCredTypeAsync(CredType requestedType);

    DeviceProfilePreset DeleteDeviceProfilePreset(string presetID);

    ResolvedDeviceProfile ResolveDeviceProfile(XIVAccount account);

    ResolvedDeviceProfile ResolveDeviceProfile(string? userName, XIVAccountType accountType);
}
