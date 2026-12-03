using System.Text;
using System.Text.Json;
using Serilog;
using XIVLauncher.Accounts.DeviceProfiles;
using XIVLauncher.Core;

namespace XIVLauncher.Accounts;

/// <summary>
///     设备预设的存储、解析、轮换与账号绑定.
/// </summary>
public sealed class DeviceProfileService
(
    AppPaths          paths,
    AccountRepository repository
) : IDeviceProfileService
{
    private static readonly JsonSerializerOptions StoreJSONOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented               = true
    };

    private const int STORE_IO_ATTEMPTS = 3;

    private const int STORE_IO_DELAY_MS = 100;

    private readonly string legacySharedDeviceProfilePath = paths.SharedDeviceProfilePath;

    private readonly string presetStorePath = paths.DeviceProfilePresetStorePath;

    private DeviceProfilePresetStoreState? store;

    /// <summary>
    ///     缓存的设备预设对应的文件时间戳与长度, 用于发现其它进程写入的新内容.
    /// </summary>
    private (long LastWriteUTCTicks, long Length)? storeStamp;

    /// <summary>
    ///     规范化设备预设轮换天数, 保证值始终落在有效范围内.
    /// </summary>
    public static int NormalizeRotationDays
    (
        int rotationDays
    ) =>
        rotationDays < 1 ?
            AccountService.DEFAULT_DEVICE_PROFILE_ROTATION_DAYS :
            rotationDays;

    /// <summary>
    ///     将解析后的设备配置回写到账号.
    /// </summary>
    public static void ApplyResolvedDeviceProfile
    (
        XIVAccount            account,
        ResolvedDeviceProfile resolvedDeviceProfile
    )
    {
        account.DeviceProfileDynamicEnabled = resolvedDeviceProfile.DynamicEnabled;
        account.IsDeviceProfileRotation     = resolvedDeviceProfile.IsRotationEnabled;
        account.DeviceProfileRotationDays   = NormalizeRotationDays(resolvedDeviceProfile.RotationDays);

        if (!resolvedDeviceProfile.DynamicEnabled)
            return;

        ClearLegacySnapshot(account);
        account.DeviceProfilePresetID              = resolvedDeviceProfile.PresetID ?? string.Empty;
        account.DeviceProfileLastGeneratedUTCTicks = resolvedDeviceProfile.LastGeneratedUTCTicks;
    }

    /// <summary>
    ///     获取设备预设列表, 按显示名称升序排列.
    /// </summary>
    public IReadOnlyList<DeviceProfilePreset> GetPresets()
    {
        var state = GetStoreState();
        return [.. state.Presets.OrderBy(preset => preset.DisplayName, StringComparer.Ordinal)];
    }

    public DeviceProfilePreset? FindPreset
    (
        string? presetID
    ) =>
        FindPresetByID(GetStoreState(), presetID);

    public DeviceProfilePreset GetSharedPreset()
    {
        var state  = GetStoreState();
        var preset = FindPresetByID(state, state.SharedPresetID);
        if (preset != null)
            return preset;

        if (state.Presets.Count != 0)
        {
            var normalizedState = new DeviceProfilePresetStoreState
            {
                Version        = state.Version,
                SharedPresetID = state.Presets[0].ID,
                Presets        = [.. state.Presets]
            };

            PersistStoreState(normalizedState);
            return normalizedState.Presets[0];
        }

        var created = CreatePresetCore(RealMachineInfo.CreateSnapshot(), DateTimeOffset.UtcNow.UtcTicks);
        var fallbackState = new DeviceProfilePresetStoreState
        {
            SharedPresetID = created.ID,
            Presets        = [created]
        };

        PersistStoreState(fallbackState);
        return created;
    }

    /// <summary>
    ///     解析账号当前应使用的设备配置, 必要时同步落盘.
    /// </summary>
    public ResolvedDeviceProfile Resolve
    (
        XIVAccount? account,
        bool        persistChanges
    )
    {
        var sharedPreset = GetSharedPreset();

        if (account == null)
        {
            return new ResolvedDeviceProfile
            (
                sharedPreset.ToSnapshot(),
                null,
                false,
                true,
                AccountService.DEFAULT_DEVICE_PROFILE_ROTATION_DAYS,
                sharedPreset.GeneratedUTCTicks
            );
        }

        var isChanged = NormalizeSettings(account) || MigrateLegacyProfile(account);

        if (!account.DeviceProfileDynamicEnabled)
        {
            if (isChanged && persistChanges)
                repository.Upsert(account);

            return new ResolvedDeviceProfile
            (
                sharedPreset.ToSnapshot(),
                null,
                false,
                account.IsDeviceProfileRotation,
                NormalizeRotationDays(account.DeviceProfileRotationDays),
                sharedPreset.GeneratedUTCTicks
            );
        }

        var nowUTC        = DateTimeOffset.UtcNow;
        var accountPreset = EnsureAccountPreset(account, sharedPreset, nowUTC, ref isChanged);

        if (ShouldRotate(account, nowUTC))
        {
            accountPreset = AssignPresetToAccount(account, FakeMachineInfo.CreateSnapshot(), nowUTC.UtcTicks);
            isChanged     = true;
        }

        if (isChanged && persistChanges)
            repository.Upsert(account);

        return new ResolvedDeviceProfile
        (
            accountPreset.ToSnapshot(),
            account.DeviceProfilePresetID,
            account.DeviceProfileDynamicEnabled,
            account.IsDeviceProfileRotation,
            NormalizeRotationDays(account.DeviceProfileRotationDays),
            account.DeviceProfileLastGeneratedUTCTicks
        );
    }

    /// <summary>
    ///     更新账号的设备预设开关和轮换策略.
    /// </summary>
    public void UpdateSettings
    (
        XIVAccount account,
        bool       dynamicEnabled,
        bool       isDeviceProfileRotation,
        int        rotationDays
    )
    {
        account.DeviceProfileDynamicEnabled = dynamicEnabled;
        account.IsDeviceProfileRotation     = isDeviceProfileRotation;
        account.DeviceProfileRotationDays   = NormalizeRotationDays(rotationDays);

        repository.Upsert(account);
    }

    /// <summary>
    ///     保存账号使用的设备预设选择并落盘.
    /// </summary>
    public DeviceProfilePreset SaveSelection
    (
        XIVAccount            account,
        DeviceProfileSnapshot snapshot,
        long                  generatedUTCTicks,
        string?               remark
    )
    {
        var preset = ApplySelection(account, snapshot, generatedUTCTicks, remark);
        repository.Upsert(account);
        return preset;
    }

    /// <summary>
    ///     将设备快照应用到账号, 但不直接保存.
    /// </summary>
    public DeviceProfilePreset ApplySelection
    (
        XIVAccount            account,
        DeviceProfileSnapshot snapshot,
        long                  generatedUTCTicks,
        string?               remark
    ) =>
        AssignPresetToAccount(account, snapshot, NormalizeGeneratedUTCTicks(generatedUTCTicks), remark);

    /// <summary>
    ///     保存账号设备预设选择, 直接指定预设.
    /// </summary>
    public DeviceProfilePreset SaveSelection
    (
        XIVAccount          account,
        DeviceProfilePreset preset
    )
    {
        var found = FindPreset(preset.ID) ?? throw new InvalidOperationException("目标预设不存在。");

        account.DeviceProfilePresetID              = found.ID;
        account.DeviceProfileLastGeneratedUTCTicks = found.GeneratedUTCTicks;
        ClearLegacySnapshot(account);
        repository.Upsert(account);

        return found;
    }

    /// <summary>
    ///     保存共享设备预设选择.
    /// </summary>
    public DeviceProfilePreset SaveSharedSelection
    (
        DeviceProfileSnapshot snapshot,
        long                  generatedUTCTicks,
        string?               remark
    )
    {
        var state  = GetStoreState();
        var result = FindOrCreatePreset(state, snapshot, NormalizeGeneratedUTCTicks(generatedUTCTicks), remark);

        PersistStoreState
        (
            new DeviceProfilePresetStoreState
            {
                Version        = state.Version,
                SharedPresetID = result.Preset.ID,
                Presets        = result.State.Presets
            }
        );

        return result.Preset;
    }

    /// <summary>
    ///     保存共享设备预设选择, 直接指定预设.
    /// </summary>
    public DeviceProfilePreset SaveSharedSelection
    (
        DeviceProfilePreset preset
    )
    {
        var state = GetStoreState();
        var found = FindPresetByID(state, preset.ID) ?? throw new InvalidOperationException("目标预设不存在。");

        PersistStoreState
        (
            new DeviceProfilePresetStoreState
            {
                Version        = state.Version,
                SharedPresetID = found.ID,
                Presets        = state.Presets
            }
        );

        return found;
    }

    /// <summary>
    ///     显式创建新的设备预设.
    /// </summary>
    public DeviceProfilePreset CreatePreset
    (
        DeviceProfileSnapshot snapshot,
        long                  generatedUTCTicks,
        string?               remark
    )
    {
        var state   = GetStoreState();
        var created = CreatePresetCore(snapshot, NormalizeGeneratedUTCTicks(generatedUTCTicks), remark);
        var presets = state.Presets.ToList();
        presets.Insert(0, created);

        PersistStoreState
        (
            new DeviceProfilePresetStoreState
            {
                Version        = state.Version,
                SharedPresetID = state.SharedPresetID,
                Presets        = presets
            }
        );

        return created;
    }

    /// <summary>
    ///     删除设备预设并处理账号引用.
    /// </summary>
    public DeviceProfilePreset DeletePreset
    (
        string                    presetID,
        IReadOnlyList<XIVAccount> accounts
    )
    {
        var state         = GetStoreState();
        var removedPreset = FindPresetByID(state, presetID) ?? throw new InvalidOperationException("目标预设不存在。");
        if (state.Presets.Count <= 1)
            throw new InvalidOperationException("至少需要保留一个预设。");

        var presets = state.Presets
                           .Where(preset => !string.Equals(preset.ID, presetID, StringComparison.Ordinal))
                           .ToList();

        var replacementPreset = presets.FirstOrDefault(preset => preset.Matches(removedPreset.ToSnapshot())) ??
                                (string.Equals(state.SharedPresetID, presetID, StringComparison.Ordinal) ?
                                     presets[0] :
                                     FindPresetByID(state, state.SharedPresetID) ?? presets[0]);

        PersistStoreState
        (
            new DeviceProfilePresetStoreState
            {
                Version = state.Version,
                SharedPresetID = string.Equals(state.SharedPresetID, presetID, StringComparison.Ordinal) ?
                                     replacementPreset.ID :
                                     state.SharedPresetID,
                Presets = presets
            }
        );

        foreach (var account in accounts.Where(account => string.Equals(account.DeviceProfilePresetID, presetID, StringComparison.Ordinal)).ToArray())
        {
            account.DeviceProfilePresetID              = replacementPreset.ID;
            account.DeviceProfileLastGeneratedUTCTicks = replacementPreset.GeneratedUTCTicks;
            ClearLegacySnapshot(account);
            repository.Upsert(account);
        }

        // 其它进程新增、本进程未加载的账号同样改用替代预设
        var trackedIDs = accounts.Select(account => account.ID).ToHashSet(StringComparer.Ordinal);
        var untrackedRecords = repository.FindByPresetID(presetID)
                                         .Where(record => !string.IsNullOrWhiteSpace(record.ID) && !trackedIDs.Contains(record.ID));

        foreach (var record in untrackedRecords)
        {
            record.DeviceProfilePresetID              = replacementPreset.ID;
            record.DeviceProfileLastGeneratedUTCTicks = replacementPreset.GeneratedUTCTicks;
            ClearLegacySnapshot(record);
            repository.Upsert(record);
        }

        return replacementPreset;
    }

    /// <summary>
    ///     删除不再被任何账号或共享项引用的预设.
    /// </summary>
    public void CleanupUnusedPreset
    (
        string                    presetID,
        IReadOnlyList<XIVAccount> accounts,
        string                    excludedAccountID
    )
    {
        if (string.IsNullOrWhiteSpace(presetID))
            return;

        var state = GetStoreState();

        if (string.Equals(state.SharedPresetID, presetID, StringComparison.Ordinal)                                          ||
            accounts.Any(existing => string.Equals(existing.DeviceProfilePresetID, presetID, StringComparison.Ordinal)) ||
            repository.IsPresetUsed(presetID, excludedAccountID))
            return;

        var presets = state.Presets
                           .Where(preset => !string.Equals(preset.ID, presetID, StringComparison.Ordinal))
                           .ToList();

        PersistStoreState
        (
            new DeviceProfilePresetStoreState
            {
                Version        = state.Version,
                SharedPresetID = state.SharedPresetID,
                Presets        = presets
            }
        );
    }

    /// <summary>
    ///     将旧版共享设备信息与账号内嵌设备信息迁移到预设存储.
    /// </summary>
    public void MigrateLegacyProfiles
    (
        IReadOnlyList<XIVAccount> accounts
    )
    {
        _ = GetStoreState();

        foreach (var account in accounts.ToArray())
        {
            if (!MigrateLegacyProfile(account))
                continue;

            repository.Upsert(account);
        }
    }

    private static bool HasDeviceProfile
    (
        DeviceProfileSnapshot snapshot
    ) =>
        !string.IsNullOrWhiteSpace(snapshot.DeviceID) && !string.IsNullOrWhiteSpace(snapshot.MacAddress) && !string.IsNullOrWhiteSpace(snapshot.HostName);

    private static bool HasDeviceProfile
    (
        XIVAccount account
    ) =>
        !string.IsNullOrWhiteSpace(account.DeviceProfileDeviceID)   &&
        !string.IsNullOrWhiteSpace(account.DeviceProfileMacAddress) &&
        !string.IsNullOrWhiteSpace(account.DeviceProfileHostName);

    private static DeviceProfileSnapshot CreateSnapshot
    (
        XIVAccount account
    ) =>
        new()
        {
            DeviceID   = account.DeviceProfileDeviceID,
            MacAddress = account.DeviceProfileMacAddress,
            HostName   = account.DeviceProfileHostName
        };

    private static void ClearLegacySnapshot
    (
        XIVAccount account
    )
    {
        account.DeviceProfileDeviceID   = string.Empty;
        account.DeviceProfileMacAddress = string.Empty;
        account.DeviceProfileHostName   = string.Empty;
    }

    private static bool ShouldRotate
    (
        XIVAccount     account,
        DateTimeOffset nowUTC
    )
    {
        if (!account.DeviceProfileDynamicEnabled || !account.IsDeviceProfileRotation)
            return false;

        if (account.DeviceProfileLastGeneratedUTCTicks <= 0)
            return true;

        var lastGeneratedUTC = new DateTimeOffset(account.DeviceProfileLastGeneratedUTCTicks, TimeSpan.Zero);
        var interval         = TimeSpan.FromDays(NormalizeRotationDays(account.DeviceProfileRotationDays));
        return nowUTC - lastGeneratedUTC >= interval;
    }

    private static bool NormalizeSettings
    (
        XIVAccount account
    )
    {
        var normalizedRotationDays = NormalizeRotationDays(account.DeviceProfileRotationDays);
        var isChanged              = false;

        if (account.DeviceProfileRotationDays != normalizedRotationDays)
        {
            account.DeviceProfileRotationDays = normalizedRotationDays;
            isChanged                         = true;
        }

        return isChanged;
    }

    private static DeviceProfilePresetStoreState? NormalizeStoreState
    (
        DeviceProfilePresetStoreState? state
    )
    {
        if (state is null)
            return null;

        var presets        = new List<DeviceProfilePreset>(state.Presets.Count);
        var sharedPresetID = string.Empty;

        foreach (var preset in state.Presets)
        {
            var snapshot = preset.ToSnapshot();
            if (!HasDeviceProfile(snapshot))
                continue;

            var normalizedPreset = new DeviceProfilePreset
            {
                ID = string.IsNullOrWhiteSpace(preset.ID) ?
                         Guid.NewGuid().ToString("N") :
                         preset.ID,
                Remark            = NormalizePresetRemark(preset.Remark),
                DeviceID          = snapshot.DeviceID,
                MacAddress        = snapshot.MacAddress,
                HostName          = snapshot.HostName,
                GeneratedUTCTicks = NormalizeGeneratedUTCTicks(preset.GeneratedUTCTicks)
            };

            var existingIndex = presets.FindIndex(existing => existing.Matches(snapshot));

            if (existingIndex >= 0)
            {
                var existing                = presets[existingIndex];
                var mergedGeneratedUTCTicks = Math.Max(existing.GeneratedUTCTicks, normalizedPreset.GeneratedUTCTicks);
                var mergedRemark = string.IsNullOrWhiteSpace(existing.Remark) ?
                                       normalizedPreset.Remark :
                                       existing.Remark;
                if (mergedGeneratedUTCTicks != existing.GeneratedUTCTicks || !string.Equals(mergedRemark, existing.Remark, StringComparison.Ordinal))
                    presets[existingIndex] = existing.WithGeneratedUTCTicks(mergedGeneratedUTCTicks, mergedRemark);

                if (string.Equals(state.SharedPresetID, preset.ID, StringComparison.Ordinal))
                    sharedPresetID = presets[existingIndex].ID;

                continue;
            }

            presets.Add(normalizedPreset);

            if (string.Equals(state.SharedPresetID, preset.ID, StringComparison.Ordinal))
                sharedPresetID = normalizedPreset.ID;
        }

        if (presets.Count == 0)
            return null;

        if (string.IsNullOrWhiteSpace(sharedPresetID))
            sharedPresetID = presets[0].ID;

        return new DeviceProfilePresetStoreState
        {
            Version        = 1,
            SharedPresetID = sharedPresetID,
            Presets        = [.. presets]
        };
    }

    private static DeviceProfilePreset? FindPresetByID
    (
        DeviceProfilePresetStoreState state,
        string?                       presetID
    ) =>
        string.IsNullOrWhiteSpace(presetID) ?
            null :
            state.Presets.FirstOrDefault(preset => string.Equals(preset.ID, presetID, StringComparison.Ordinal));

    private static (DeviceProfilePresetStoreState State, DeviceProfilePreset Preset) FindOrCreatePreset
    (
        DeviceProfilePresetStoreState state,
        DeviceProfileSnapshot         snapshot,
        long                          generatedUTCTicks,
        string?                       remark = null
    )
    {
        var presets       = state.Presets.ToList();
        var existingIndex = presets.FindIndex(preset => preset.Matches(snapshot));

        if (existingIndex >= 0)
        {
            var existing = presets[existingIndex];
            var normalizedRemark = remark == null ?
                                       existing.Remark :
                                       NormalizePresetRemark(remark);
            var updatedGeneratedTicks = Math.Max(existing.GeneratedUTCTicks, generatedUTCTicks);

            if (existing.GeneratedUTCTicks == updatedGeneratedTicks && string.Equals(existing.Remark, normalizedRemark, StringComparison.Ordinal))
                return (state, existing);

            var updated = existing.WithGeneratedUTCTicks(updatedGeneratedTicks, normalizedRemark);
            presets[existingIndex] = updated;
            var updatedState = new DeviceProfilePresetStoreState
            {
                Version        = state.Version,
                SharedPresetID = state.SharedPresetID,
                Presets        = presets
            };
            return (updatedState, updated);
        }

        var created = CreatePresetCore(snapshot, generatedUTCTicks, remark);
        presets.Add(created);
        var createdState = new DeviceProfilePresetStoreState
        {
            Version        = state.Version,
            SharedPresetID = state.SharedPresetID,
            Presets        = presets
        };
        return (createdState, created);
    }

    private static DeviceProfilePreset CreatePresetCore
    (
        DeviceProfileSnapshot snapshot,
        long                  generatedUTCTicks,
        string?               remark = null
    ) =>
        new()
        {
            ID                = Guid.NewGuid().ToString("N"),
            Remark            = NormalizePresetRemark(remark),
            DeviceID          = snapshot.DeviceID,
            MacAddress        = snapshot.MacAddress,
            HostName          = snapshot.HostName,
            GeneratedUTCTicks = NormalizeGeneratedUTCTicks(generatedUTCTicks)
        };

    private static long NormalizeGeneratedUTCTicks
    (
        long generatedUTCTicks
    ) =>
        generatedUTCTicks > 0 ?
            generatedUTCTicks :
            DateTimeOffset.UtcNow.UtcTicks;

    private static string NormalizePresetRemark
    (
        string? remark
    ) =>
        remark?.Trim() ?? string.Empty;

    private bool MigrateLegacyProfile
    (
        XIVAccount account
    )
    {
        var isChanged = false;

        if (HasDeviceProfile(account))
        {
            var preset = FindOrCreatePreset(CreateSnapshot(account), account.DeviceProfileLastGeneratedUTCTicks);

            if (!string.Equals(account.DeviceProfilePresetID, preset.ID, StringComparison.Ordinal))
            {
                account.DeviceProfilePresetID = preset.ID;
            }

            if (account.DeviceProfileLastGeneratedUTCTicks <= 0)
            {
                account.DeviceProfileLastGeneratedUTCTicks = NormalizeGeneratedUTCTicks(preset.GeneratedUTCTicks);
            }

            ClearLegacySnapshot(account);
            isChanged = true;
        }
        else if (!string.IsNullOrWhiteSpace(account.DeviceProfilePresetID) && FindPreset(account.DeviceProfilePresetID) == null)
        {
            account.DeviceProfilePresetID = string.Empty;
            isChanged                     = true;
        }

        return isChanged;
    }

    private DeviceProfilePreset EnsureAccountPreset
    (
        XIVAccount          account,
        DeviceProfilePreset sharedPreset,
        DateTimeOffset      nowUTC,
        ref bool            isChanged
    )
    {
        var preset = FindPreset(account.DeviceProfilePresetID);
        if (preset != null)
            return preset;

        if (HasDeviceProfile(account))
        {
            preset = AssignPresetToAccount
            (
                account,
                CreateSnapshot(account),
                account.DeviceProfileLastGeneratedUTCTicks > 0 ?
                    account.DeviceProfileLastGeneratedUTCTicks :
                    nowUTC.UtcTicks
            );
            isChanged = true;
            return preset;
        }

        preset    = AssignPresetToAccount(account, sharedPreset.ToSnapshot(), nowUTC.UtcTicks);
        isChanged = true;
        return preset;
    }

    private DeviceProfilePreset AssignPresetToAccount
    (
        XIVAccount            account,
        DeviceProfileSnapshot snapshot,
        long                  generatedUTCTicks,
        string?               remark = null
    )
    {
        var normalizedTicks = NormalizeGeneratedUTCTicks(generatedUTCTicks);
        var preset          = FindOrCreatePreset(snapshot, normalizedTicks, remark);

        account.DeviceProfilePresetID              = preset.ID;
        account.DeviceProfileLastGeneratedUTCTicks = normalizedTicks;
        ClearLegacySnapshot(account);
        return preset;
    }

    private DeviceProfilePreset FindOrCreatePreset
    (
        DeviceProfileSnapshot snapshot,
        long                  generatedUTCTicks,
        string?               remark = null
    )
    {
        var state  = GetStoreState();
        var result = FindOrCreatePreset(state, snapshot, NormalizeGeneratedUTCTicks(generatedUTCTicks), remark);
        PersistStoreState(result.State);
        return result.Preset;
    }

    private DeviceProfilePresetStoreState GetStoreState()
    {
        // 文件被其它进程改写过时重新读取, 避免基于旧副本整体写回而丢掉别人新增的预设
        var stamp = ReadStoreStamp();

        if (store == null || (stamp != null && stamp != storeStamp))
            store = LoadOrCreateStoreState();

        return store ?? throw new InvalidOperationException("设备预设状态尚未初始化");
    }

    /// <summary>
    ///     读取设备预设文件的最后写入时间与长度, 文件不存在或无法访问时返回 <see langword="null" />.
    /// </summary>
    private (long LastWriteUTCTicks, long Length)? ReadStoreStamp()
    {
        try
        {
            var info = new FileInfo(presetStorePath);
            return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    ///     以允许其它进程同时替换或删除的方式读取文件全部文本.
    /// </summary>
    private static string ReadAllTextShared
    (
        string path
    )
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private DeviceProfilePresetStoreState LoadOrCreateStoreState()
    {
        if (File.Exists(presetStorePath))
        {
            Exception? lastError = null;

            // 另一个进程正在写入时可能读到不完整的内容, 短暂等待后重试
            for (var attempt = 1; attempt <= STORE_IO_ATTEMPTS; attempt++)
            {
                try
                {
                    var stamp      = ReadStoreStamp();
                    var json       = ReadAllTextShared(presetStorePath);
                    var stored     = JsonSerializer.Deserialize<DeviceProfilePresetStoreState>(json, StoreJSONOptions);
                    var normalized = NormalizeStoreState(stored);

                    if (normalized != null)
                    {
                        store      = normalized;
                        storeStamp = stamp;

                        if (!string.Equals(JsonSerializer.Serialize(normalized, StoreJSONOptions), json, StringComparison.Ordinal))
                            PersistStoreState(normalized);

                        return normalized;
                    }

                    lastError = null;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }

                if (attempt < STORE_IO_ATTEMPTS)
                    Thread.Sleep(STORE_IO_DELAY_MS);
            }

            Log.Warning(lastError, "读取设备信息预设失败，备份原文件后重新生成。");
            BackupDamagedStoreFile();
        }

        var legacyPreset = LoadLegacySharedPreset() ?? CreatePresetCore(RealMachineInfo.CreateSnapshot(), DateTimeOffset.UtcNow.UtcTicks);

        var state = new DeviceProfilePresetStoreState
        {
            SharedPresetID = legacyPreset.ID,
            Presets        = [legacyPreset]
        };

        store = state;
        PersistStoreState(state);
        TryDeleteLegacySharedProfileFile();
        return state;
    }

    private DeviceProfilePreset? LoadLegacySharedPreset()
    {
        try
        {
            if (!File.Exists(legacySharedDeviceProfilePath))
                return null;

            var json   = File.ReadAllText(legacySharedDeviceProfilePath, Encoding.UTF8);
            var legacy = JsonSerializer.Deserialize<DeviceProfilePreset>(json, StoreJSONOptions);
            if (legacy == null || !HasDeviceProfile(legacy.ToSnapshot()))
                return null;

            return new DeviceProfilePreset
            {
                ID                = Guid.NewGuid().ToString("N"),
                Remark            = NormalizePresetRemark(legacy.Remark),
                DeviceID          = legacy.DeviceID,
                MacAddress        = legacy.MacAddress,
                HostName          = legacy.HostName,
                GeneratedUTCTicks = NormalizeGeneratedUTCTicks(legacy.GeneratedUTCTicks)
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "读取旧版共享设备信息失败，将重新生成。");
            return null;
        }
    }

    private void TryDeleteLegacySharedProfileFile()
    {
        try
        {
            if (File.Exists(legacySharedDeviceProfilePath))
                File.Delete(legacySharedDeviceProfilePath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "删除旧版共享设备信息文件失败。");
        }
    }

    private void PersistStoreState
    (
        DeviceProfilePresetStoreState state
    )
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(presetStorePath)!);
            var json = JsonSerializer.Serialize(state, StoreJSONOptions);
            WriteAllTextAtomic(presetStorePath, json);
            store      = state;
            storeStamp = ReadStoreStamp();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "保存设备信息预设失败。");
        }
    }

    /// <summary>
    ///     先写入同目录临时文件再整体替换目标文件, 其它进程只会读到完整的旧内容或新内容.
    /// </summary>
    private static void WriteAllTextAtomic
    (
        string path,
        string content
    )
    {
        var tempPath = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));

            for (var attempt = 1;; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                        File.Replace(tempPath, path, null, true);
                    else
                        File.Move(tempPath, path, true);

                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < STORE_IO_ATTEMPTS)
                {
                    // 目标文件被其它进程短暂占用时稍后重试
                    Thread.Sleep(STORE_IO_DELAY_MS);
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "删除设备信息预设临时文件失败：{TempPath}", tempPath);
            }
        }
    }

    /// <summary>
    ///     将无法解析的设备预设文件复制留存, 重新生成前不丢弃原内容.
    /// </summary>
    private void BackupDamagedStoreFile()
    {
        try
        {
            if (!File.Exists(presetStorePath))
                return;

            var backupPath = $"{presetStorePath}.corrupt-{DateTime.Now:yyyyMMddHHmmssfff}";
            File.Copy(presetStorePath, backupPath, true);
            Log.Warning("设备信息预设原文件已备份至 {BackupPath}", backupPath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "备份设备信息预设原文件失败。");
        }
    }
}
