using Serilog;
using SQLite;
using XIVLauncher.Core;

namespace XIVLauncher.Accounts;

/// <summary>
///     账号数据库的持久化访问, 负责连接建立、表结构迁移与损坏文件隔离.
/// </summary>
public sealed class AccountRepository : IDisposable
{
    private readonly string databaseJournalPath;
    private readonly string databasePath;

    /// <summary>
    ///     每个账号最近一次与数据库一致时的各列取值, 按账号 ID 索引, 用于判断内存中哪些列被本进程改动.
    /// </summary>
    private readonly Dictionary<string, object?[]> persistedAccountValues = new(StringComparer.Ordinal);

    private readonly object accountSyncRoot = new();

    private TableMapping.Column[]? accountColumns;

    private SQLiteConnection? database;

    public AccountRepository
    (
        AppPaths paths
    )
    {
        databasePath        = paths.AccountsDatabasePath;
        databaseJournalPath = $"{databasePath}-journal";
    }

    private SQLiteConnection Database =>
        database ?? throw new InvalidOperationException("数据库尚未初始化");

    /// <summary>
    ///     数据库表中除主键外的所有列.
    /// </summary>
    private TableMapping.Column[] AccountColumns =>
        accountColumns ??= Database.GetMapping<XIVAccount>().Columns.Where(column => !column.IsPK).ToArray();

    /// <summary>
    ///     打开数据库并按排序读取全部账号, 仅在数据库文件确实损坏时隔离备份后重建.
    /// </summary>
    public IReadOnlyList<XIVAccount> LoadAll()
    {
        lock (accountSyncRoot)
        {
            try
            {
                SetupDB();
            }
            catch (Exception ex) when (IsDatabaseFileDamaged(ex))
            {
                Log.Error(ex, "账号数据库文件已损坏，隔离备份后重建");

                QuarantineDamagedDatabaseFile();
                SetupDB();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "账号数据库无法打开，现有文件保持不变");

                throw new InvalidOperationException(BuildDatabaseUnavailableMessage(ex), ex);
            }

            var storedAccounts = Database.Table<XIVAccount>()
                                         .OrderBy(account => account.SortOrder)
                                         .ThenBy(account => account.Index)
                                         .ToArray();

            persistedAccountValues.Clear();

            foreach (var account in storedAccounts)
            {
                if (!string.IsNullOrWhiteSpace(account.ID))
                    persistedAccountValues[account.ID] = CaptureAccountValues(account);
            }

            return storedAccounts;
        }
    }

    /// <summary>
    ///     从数据库读出当前所有账号行的副本, 包含其它进程写入、本进程尚未加载的行.
    /// </summary>
    public IReadOnlyList<XIVAccount> ReadAll()
    {
        lock (accountSyncRoot)
            return Database.Table<XIVAccount>().ToArray();
    }

    /// <summary>
    ///     读取使用指定设备预设的账号行副本.
    /// </summary>
    public IReadOnlyList<XIVAccount> FindByPresetID
    (
        string presetID
    )
    {
        lock (accountSyncRoot)
            return Database.Table<XIVAccount>().Where(record => record.DeviceProfilePresetID == presetID).ToArray();
    }

    /// <summary>
    ///     判断数据库中除指定账号外是否还有账号使用该设备预设.
    /// </summary>
    public bool IsPresetUsed
    (
        string presetID,
        string excludedAccountID
    )
    {
        lock (accountSyncRoot)
        {
            return Database.Table<XIVAccount>()
                           .Where(record => record.DeviceProfilePresetID == presetID && record.ID != excludedAccountID)
                           .Count() != 0;
        }
    }

    /// <summary>
    ///     从数据库重新读取指定账号这一行, 本进程未改动的列采用数据库中的最新值.
    /// </summary>
    public void Refresh
    (
        XIVAccount? account
    )
    {
        if (account == null || string.IsNullOrWhiteSpace(account.ID))
            return;

        lock (accountSyncRoot)
        {
            var record = Database.Table<XIVAccount>().FirstOrDefault(a => a.ID == account.ID);

            if (record == null)
                return;

            MergeStoredAccountValues(account, record, persistedAccountValues.GetValueOrDefault(account.ID));
            account.Index                      = record.Index;
            persistedAccountValues[account.ID] = CaptureAccountValues(record);
        }
    }

    /// <summary>
    ///     为需要改写全部行的操作准备账号: 刷新内存账号, 并附带数据库中本进程尚未加载的账号.
    /// </summary>
    public List<XIVAccount> LoadForFullRewrite
    (
        IReadOnlyList<XIVAccount> tracked
    )
    {
        lock (accountSyncRoot)
        {
            foreach (var account in tracked.ToArray())
                Refresh(account);

            var trackedIDs = tracked.Select(account => account.ID).ToHashSet(StringComparer.Ordinal);
            var untracked = Database.Table<XIVAccount>()
                                    .ToArray()
                                    .Where(record => !string.IsNullOrWhiteSpace(record.ID) && !trackedIDs.Contains(record.ID));

            return [.. tracked, .. untracked];
        }
    }

    /// <summary>
    ///     将单个账号写入数据库, 只写入本进程改动过的列, 其余列采用数据库中的最新值.
    /// </summary>
    public void Upsert
    (
        XIVAccount account
    )
    {
        lock (accountSyncRoot)
            Database.RunInTransaction(() => UpsertCore(account));
    }

    /// <summary>
    ///     在同一事务中写入多个账号, 未改动的行不写入.
    /// </summary>
    public void UpsertRange
    (
        IEnumerable<XIVAccount> accounts
    )
    {
        lock (accountSyncRoot)
        {
            var snapshot = accounts.ToArray();

            Database.RunInTransaction
            (() =>
                {
                    foreach (var account in snapshot)
                        UpsertCore(account);
                }
            );
        }
    }

    /// <summary>
    ///     按账号 ID 删除数据库记录.
    /// </summary>
    public void Delete
    (
        string accountID
    )
    {
        lock (accountSyncRoot)
        {
            Database.RunInTransaction
            (() =>
                {
                    var record = Database.Table<XIVAccount>().FirstOrDefault(a => a.ID == accountID);

                    if (record != null)
                        Database.Delete(record);
                }
            );

            persistedAccountValues.Remove(accountID);
        }
    }

    /// <summary>
    ///     在已开启的事务内按列合并写入单个账号.
    /// </summary>
    private void UpsertCore
    (
        XIVAccount account
    )
    {
        var record   = Database.Table<XIVAccount>().FirstOrDefault(a => a.ID == account.ID);
        var baseline = persistedAccountValues.GetValueOrDefault(account.ID);

        if (record == null)
        {
            // 已被其它进程删除且本进程没有改动时不重新插入
            if (baseline != null && !HasLocalAccountChanges(account, baseline))
                return;

            Database.Insert(account);
        }
        else
        {
            account.Index = record.Index;

            if (MergeStoredAccountValues(account, record, baseline))
                Database.Update(account);
        }

        persistedAccountValues[account.ID] = CaptureAccountValues(account);
    }

    /// <summary>
    ///     记录账号当前各列的取值.
    /// </summary>
    private object?[] CaptureAccountValues
    (
        XIVAccount account
    ) =>
        AccountColumns.Select(column => column.GetValue(account)).ToArray();

    /// <summary>
    ///     判断账号是否存在与基准值不同的列.
    /// </summary>
    private bool HasLocalAccountChanges
    (
        XIVAccount account,
        object?[]  baseline
    )
    {
        var columns = AccountColumns;

        for (var i = 0; i < columns.Length; i++)
        {
            if (!Equals(columns[i].GetValue(account), baseline[i]))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     将数据库记录合并到内存账号: 与基准值相同的列采用数据库值, 本进程改动过的列保留内存值.
    ///     基准值为空表示所有列都按本进程改动处理, 存在需要写回数据库的列时返回 <see langword="true" />.
    /// </summary>
    private bool MergeStoredAccountValues
    (
        XIVAccount account,
        XIVAccount record,
        object?[]? baseline
    )
    {
        var columns        = AccountColumns;
        var hasLocalChange = false;

        for (var i = 0; i < columns.Length; i++)
        {
            var local  = columns[i].GetValue(account);
            var stored = columns[i].GetValue(record);

            if (Equals(local, stored))
                continue;

            if (baseline != null && Equals(local, baseline[i]))
                columns[i].SetValue(account, stored);
            else
                hasLocalChange = true;
        }

        return hasLocalChange;
    }

    /// <summary>
    ///     初始化数据库连接并执行表结构迁移.
    /// </summary>
    private void SetupDB()
    {
        database = new SQLiteConnection
        (
            databasePath,
            SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex
        );
        Database.CreateTable<XIVAccount>();
        MigrateAccountsTable();
    }

    /// <summary>
    ///     依次枚举异常及其内部异常.
    /// </summary>
    private static IEnumerable<Exception> EnumerateExceptionChain
    (
        Exception exception
    )
    {
        for (var current = exception; current != null; current = current.InnerException)
            yield return current;
    }

    /// <summary>
    ///     判断异常是否表明数据库文件本身已损坏.
    /// </summary>
    private static bool IsDatabaseFileDamaged
    (
        Exception exception
    ) =>
        EnumerateExceptionChain(exception)
            .Any(current => current is SQLiteException { Result: SQLite3.Result.NonDBFile or SQLite3.Result.Corrupt });

    /// <summary>
    ///     判断异常是否由 SQLite 运行库无法加载引起.
    /// </summary>
    private static bool IsSqliteRuntimeUnavailable
    (
        Exception exception
    ) =>
        EnumerateExceptionChain(exception)
            .Any(current => current is DllNotFoundException or BadImageFormatException or TypeInitializationException or FileLoadException);

    /// <summary>
    ///     构造数据库不可用时的用户提示, 明确说明数据库文件未被改动.
    /// </summary>
    private string BuildDatabaseUnavailableMessage
    (
        Exception exception
    )
    {
        if (IsSqliteRuntimeUnavailable(exception))
            return $"SQLite 运行库加载失败，账号数据库 {databasePath} 保持不变。{Environment.NewLine}"               +
                   "请检查安装目录中的 SQLite-net.dll、SQLitePCLRaw.batteries_v2.dll、SQLitePCLRaw.core.dll、" +
                   "SQLitePCLRaw.provider.e_sqlite3.dll 与 e_sqlite3.dll 是否完整，"                     +
                   "并确认安全软件或云同步软件未损坏或占用这些文件，之后修复或重新安装启动器。";

        return $"账号数据库 {databasePath} 无法打开，该文件保持不变。{Environment.NewLine}" + $"请关闭可能占用它的程序（例如云同步、备份工具或另一个启动器实例）后重试。{Environment.NewLine}" + $"{exception.Message}";
    }

    /// <summary>
    ///     关闭并释放当前数据库连接.
    /// </summary>
    private void CloseDatabase()
    {
        var connection = database;

        if (connection == null)
            return;

        database = null;

        try
        {
            connection.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "释放账号数据库连接失败");
        }
    }

    /// <summary>
    ///     关闭数据库连接; 用完即弃的实例（如只为写一行而打开的）调用它, 免得文件一直被占着.
    /// </summary>
    public void Dispose() =>
        CloseDatabase();

    /// <summary>
    ///     将损坏的数据库文件改名留存, 不删除用户数据.
    /// </summary>
    private void QuarantineDamagedDatabaseFile()
    {
        CloseDatabase();

        if (!File.Exists(databasePath))
            return;

        var quarantinePath = $"{databasePath}.corrupt-{DateTime.Now:yyyyMMddHHmmssfff}";

        try
        {
            File.Move(databasePath, quarantinePath);

            if (File.Exists(databaseJournalPath))
                File.Move(databaseJournalPath, $"{quarantinePath}-journal");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException
            (
                $"账号数据库已损坏，但无法将其改名备份。请关闭可能占用 {databasePath} 的程序后重试。",
                ex
            );
        }

        Log.Warning("账号数据库已备份至 {QuarantinePath}", quarantinePath);
    }

    /// <summary>
    ///     为旧版数据库补齐缺失的列并将历史数据迁移到新列.
    /// </summary>
    private void MigrateAccountsTable()
    {
        var columns = Database.Query<SQLiteTableColumn>("PRAGMA table_info(\"XIVAccount\")")
                              .Select(column => column.name)
                              .ToHashSet(StringComparer.OrdinalIgnoreCase);

        EnsureColumn(columns, "DeviceProfileDeviceId",       "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(columns, "DeviceProfileMacAddress",     "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(columns, "DeviceProfileHostName",       "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(columns, "DeviceProfilePresetId",       "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(columns, "DeviceProfileDynamicEnabled", "INTEGER NOT NULL DEFAULT 0");
        var addedRotationColumn = EnsureColumn(columns, "IsDeviceProfileRotation", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(columns, "DeviceProfileRotationDays",          $"INTEGER NOT NULL DEFAULT {AccountService.DEFAULT_DEVICE_PROFILE_ROTATION_DAYS}");
        EnsureColumn(columns, "DeviceProfileLastGeneratedUtcTicks", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(columns, "WeGameTokenSecret",                  "TEXT");
        EnsureColumn(columns, "LoginSessionSecret",                 "TEXT");
        var addedWeGameLoginAccount = EnsureColumn(columns, "WeGameLoginAccount", "TEXT NOT NULL DEFAULT ''");
        var addedSortOrder          = EnsureColumn(columns, "SortOrder",          "INTEGER NOT NULL DEFAULT 0");

        if (addedRotationColumn && columns.Contains("DeviceProfileRotationMode"))
            Database.Execute("UPDATE \"XIVAccount\" SET \"IsDeviceProfileRotation\" = CASE WHEN \"DeviceProfileRotationMode\" = 0 THEN 1 ELSE 0 END");

        if (addedWeGameLoginAccount)
            Database.Execute("UPDATE \"XIVAccount\" SET \"WeGameLoginAccount\" = COALESCE(\"LoginAccount\", '') WHERE \"AccountType\" = 1");

        Database.Execute
        (
            "UPDATE \"XIVAccount\" SET \"WeGameLoginAccount\" = COALESCE(\"LoginAccount\", '') WHERE \"AccountType\" = 1 AND (\"WeGameLoginAccount\" IS NULL OR \"WeGameLoginAccount\" = '')"
        );

        if (addedSortOrder)
            Database.Execute("UPDATE \"XIVAccount\" SET \"SortOrder\" = COALESCE(\"index\", 0)");
    }

    private bool EnsureColumn
    (
        HashSet<string> columns,
        string          columnName,
        string          definition
    )
    {
        if (columns.Contains(columnName))
            return false;

        Database.Execute($"ALTER TABLE \"XIVAccount\" ADD COLUMN \"{columnName}\" {definition}");
        columns.Add(columnName);
        return true;
    }

    private sealed class SQLiteTableColumn
    {
        public string name { get; set; } = string.Empty;
    }
}
