using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XIVLauncher.Accounts;
using XIVLauncher.Accounts.Cred;
using XIVLauncher.Core;
using XIVLauncher.Core.Constants;
using XIVLauncher.Core.Utilities;
using XIVLauncher.Game.CompanionApp;
using XIVLauncher.Dalamud;
using XIVLauncher.Minion;
using XIVLauncher.Login.WeGame;
using XIVLauncher.Settings;
using XIVLauncher.Windows.Services;

namespace XIVLauncher.Windows.ViewModel;

public sealed partial class SettingsWindowViewModel : ObservableObject
{
    public ObservableCollection<CompanionAppEntry>  CompanionAppEntries { get; } = [];
    public ObservableCollection<CredTypeOptionItem> CredTypeOptions     { get; } = [];

    public bool CanEditSelectedCompanionApp =>
        SelectedCompanionAppEntry?.CompanionApp != null;

    public bool GamePathWarningVisibility =>
        !string.IsNullOrWhiteSpace(GamePathWarningMessage);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenBackupToolCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenOriginalLauncherCommand))]
    public partial string GamePath { get; set; } = string.Empty;

    partial void OnGamePathChanged
    (
        string value
    ) =>
        RefreshGamePathWarning(value);

    [ObservableProperty]
    public partial string PatchPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string WeGamePath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string InternationalGamePath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool AskBeforePatching { get; set; }

    [ObservableProperty]
    public partial bool ExitLauncherAfterGameExit { get; set; }

    [ObservableProperty]
    public partial bool KeepPatches { get; set; }

    [ObservableProperty]
    public partial bool AutoLoginToLastAccount { get; set; }

    [ObservableProperty]
    public partial bool RequireDeviceProfileSetupForNewAccountLogin { get; set; }

    [ObservableProperty]
    public partial bool RequireDeviceProfileSetupForQRCodeLogin { get; set; }

    public decimal? DalamudInjectionDelayMs
    {
        get;
        set
        {
            var clamped = value.HasValue ?
                              Math.Clamp(value.Value, 0, DalamudLaunchOptions.MAX_DELAY_INITIALIZE_MS) :
                              value;

            // 即便钳制后与当前值相同, 也要刷新 TextBox, 把超限的输入回退到上限
            if (!SetProperty(ref field, clamped) && value != clamped)
                OnPropertyChanged();
        }
    }

    [ObservableProperty]
    public partial decimal? ManualInjectDelayMs { get; set; }

    [ObservableProperty]
    public partial bool EnableHooks { get; set; }

    #region Minion

    /// <summary>
    ///     Minion 安装目录, 空表示自动查找（见 <see cref="MinionInstall.InstallPath" />）
    /// </summary>
    [ObservableProperty]
    public partial string MinionInstallPath { get; set; } = string.Empty;

    /// <summary>
    ///     Minion 论坛账号（-minionid）, 只在本机没有 Cat 工作台的卡文件时使用
    /// </summary>
    [ObservableProperty]
    public partial string MinionId { get; set; } = string.Empty;

    /// <summary>
    ///     Minion 账号密码, 明文 —— MinionLauncher 的 -minionpass 只接受明文; 只在本机没有 Cat 工作台的卡文件时使用
    /// </summary>
    [ObservableProperty]
    public partial string MinionPassword { get; set; } = string.Empty;

    /// <summary>
    ///     游戏窗口出现后等多久再挂 bot（毫秒）；两个都开时会自动排在 Dalamud 之后, 见 <c>MinionAttacher</c>
    /// </summary>
    [ObservableProperty]
    public partial decimal? MinionAttachDelayMs { get; set; }

    /// <summary>
    ///     「检测」按钮的结果
    /// </summary>
    [ObservableProperty]
    public partial string MinionDetectResult { get; set; } = string.Empty;

    /// <summary>
    ///     启动页挂 Minion 时卡从哪里来（Cat 工作台的卡文件或 MINIONAPP 的 Accounts.json）
    /// </summary>
    [ObservableProperty]
    public partial string MinionCardSourceText { get; set; } = string.Empty;

    [RelayCommand]
    private void DetectMinionInstall()
    {
        string installPath;
        string launcherLine;

        if (string.IsNullOrWhiteSpace(MinionInstallPath))
        {
            installPath  = MinionInstall.InstallPath;
            launcherLine = MinionInstall.IsLauncherPresent(installPath)
                               ? $"✔ 自动找到 {MinionInstall.GetLauncherExePath(installPath)}"
                               : $"✘ 各个硬盘的 MINI 目录下都没有 {MinionInstall.LAUNCHER_EXE_NAME}, 请指定安装目录";
        }
        else
        {
            installPath       = MinionInstallPath.Trim();
            MinionInstallPath = installPath;

            var launcherExePath = MinionInstall.GetLauncherExePath(installPath);
            launcherLine = MinionInstall.IsLauncherPresent(installPath)
                               ? $"✔ 找到 {launcherExePath}"
                               : $"✘ 未找到 {launcherExePath}";
        }

        var lines   = new List<string> { launcherLine };
        var choices = MinionCardSource.Load(installPath: installPath);

        if (choices.Workbench is { } file)
            lines.Add(file.Cards.Count > 0 ? $"✔ {choices.SourceText}" : $"✘ {choices.SourceText}, 没有可用的卡");
        else if (choices.GroupLoadError != null)
            lines.Add($"✘ {choices.GroupLoadError}");
        else
        {
            // 界面版只起国服, 只数国服行
            var accountsPath = MinionAccounts.GetAccountsJsonPath(installPath);
            var groups       = MinionCardSource.GroupsFor(choices.Groups, MinionCards.VARIANT_CN, MinionAccounts.ConfiguredCnGameRoots());
            lines.Add
            (
                groups.Count > 0
                    ? $"✔ {accountsPath}: {groups.Count} 个分组 / {groups.Sum(group => group.Accounts.Count)} 个国服账号（{string.Join("、", groups.Select(group => group.Id))}）"
                    : $"✘ {accountsPath} 里没有国服的账号行"
            );
        }

        MinionCardSourceText = choices.SourceText;
        MinionDetectResult   = string.Join(Environment.NewLine, lines);
    }

    #endregion

    [ObservableProperty]
    public partial string LaunchArgs { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int DpiAwarenessIndex { get; set; } = (int)DPIAwareness.Unaware;

    [ObservableProperty]
    public partial decimal? SpeedLimitMb { get; set; }

    [ObservableProperty]
    public partial CredType SelectedCredType { get; set; } = CredType.WindowsCredManager;

    partial void OnSelectedCredTypeChanged
    (
        CredType value
    ) =>
        SyncSelectedCredTypeOption(value);

    [ObservableProperty]
    public partial CredTypeOptionItem? SelectedCredTypeOption { get; set; }

    partial void OnSelectedCredTypeOptionChanged
    (
        CredTypeOptionItem? value
    )
    {
        if (value == null || SelectedCredType == value.Value)
            return;

        SelectedCredType = value.Value;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditSelectedCompanionAppCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedCompanionAppCommand))]
    public partial CompanionAppEntry? SelectedCompanionAppEntry { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GamePathWarningVisibility))]
    public partial string GamePathWarningMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string VersionLabelText { get; set; } = "XIVLauncher";

    [ObservableProperty]
    public partial string CommitLabelText { get; set; } = string.Empty;

    private const int BYTES_TO_MB = 1048576;

    private readonly IAccountService        accountService;
    private readonly AppPaths               appPaths;
    private readonly ICredentialService     credentialService;
    private readonly IDialogService         dialogService;
    private readonly IExternalLaunchService externalLaunchService;
    private readonly ISettingsStore         settingsStore;

    internal SettingsWindowViewModel
    (
        ISettingsStore         settingsStore,
        IAccountService        accountService,
        ICredentialService     credentialService,
        IDialogService         dialogService,
        IExternalLaunchService externalLaunchService,
        AppPaths               appPaths
    )
    {
        this.settingsStore         = settingsStore;
        this.accountService        = accountService;
        this.credentialService     = credentialService;
        this.dialogService         = dialogService;
        this.externalLaunchService = externalLaunchService;
        this.appPaths              = appPaths;

        InitializeCredTypeOptions();
        ReloadFromSettings();
    }

    [RelayCommand]
    private void AddCompanionApp()
    {
        var result = dialogService.ShowCompanionAppSetup();
        if (result == null || string.IsNullOrWhiteSpace(result.FilePath))
            return;

        CompanionAppEntries.Add
        (
            new CompanionAppEntry
            {
                IsEnabled    = true,
                CompanionApp = result
            }
        );
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedCompanionApp))]
    private void EditSelectedCompanionApp()
    {
        if (SelectedCompanionAppEntry?.CompanionApp is not { } companionApp)
            return;

        var index  = CompanionAppEntries.IndexOf(SelectedCompanionAppEntry);
        var result = dialogService.ShowCompanionAppSetup(companionApp);
        if (result == null || index < 0)
            return;

        CompanionAppEntries[index] = new CompanionAppEntry
        {
            IsEnabled    = SelectedCompanionAppEntry.IsEnabled,
            CompanionApp = result
        };
        SelectedCompanionAppEntry = CompanionAppEntries[index];
    }

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedCompanionApp))]
    private void RemoveSelectedCompanionApp()
    {
        if (SelectedCompanionAppEntry == null)
            return;

        CompanionAppEntries.Remove(SelectedCompanionAppEntry);
        SelectedCompanionAppEntry = null;
    }

    private bool CanRemoveSelectedCompanionApp() =>
        SelectedCompanionAppEntry != null;

    [RelayCommand]
    private void OpenGitHub() =>
        externalLaunchService.OpenURL(Links.REPO_URL);

    [RelayCommand(CanExecute = nameof(CanOpenGamePathCommand))]
    private void OpenBackupTool()
    {
        if (string.IsNullOrWhiteSpace(GamePath))
            return;

        externalLaunchService.OpenExecutable(Path.Combine(GamePath, "boot", "ffxivconfig64.exe"));
    }

    [RelayCommand(CanExecute = nameof(CanOpenGamePathCommand))]
    private void OpenOriginalLauncher()
    {
        var gamePath = !string.IsNullOrWhiteSpace(GamePath) ?
                           new DirectoryInfo(GamePath) :
                           settingsStore.Settings.Game.GamePath;

        if (gamePath == null)
            return;

        GameHelpers.StartOfficialLauncher(gamePath);
    }

    private bool CanOpenGamePathCommand() =>
        !string.IsNullOrWhiteSpace(GamePath);

    [RelayCommand]
    private void OpenAdvancedSettings() =>
        dialogService.ShowAdvancedSettings();

    public void OpenLicense() =>
        externalLaunchService.OpenPath(Path.Combine(appPaths.ResourcesPath, "LICENSE.txt"));

    public void OpenChangelog()
    {
        var version = AppUtil.GetAssemblyVersion();
        if (!string.IsNullOrWhiteSpace(version))
            dialogService.ShowChangelog(version);
    }

    public void OpenSharedDeviceProfile() =>
        dialogService.ShowSharedDeviceProfileSettings();

    public void OpenFirstTimeSetup()
    {
        if (!dialogService.ShowFirstTimeSetup(out _))
            return;

        ReloadFromSettings();
    }

    public void ReloadFromSettings()
    {
        var settings  = settingsStore.Settings;
        var patchPath = AppPaths.ResolvePatchPath(settings.Game.PatchPath, appPaths.RoamingPath);

        GamePath   = settings.Game.GamePath?.FullName ?? string.Empty;
        PatchPath  = patchPath.FullName;
        WeGamePath = settings.Game.WeGamePath?.FullName ?? string.Empty;
        InternationalGamePath = settings.Game.InternationalGamePath?.FullName ?? string.Empty;

        AskBeforePatching                           = settings.Patch.AskBeforePatchInstall;
        ExitLauncherAfterGameExit                   = settings.Game.ExitLauncherWhenGameExit;
        KeepPatches                                 = settings.Patch.KeepPatches;
        AutoLoginToLastAccount                      = settings.Login.AutoLoginToLastAccount;
        RequireDeviceProfileSetupForNewAccountLogin = settings.Login.RequireDeviceProfileSetupForNewLogin;
        RequireDeviceProfileSetupForQRCodeLogin     = settings.Login.RequireDeviceProfileSetupForQRCodeLogin;
        DalamudInjectionDelayMs                     = settings.Dalamud.InjectionDelayMS;
        ManualInjectDelayMs                         = settings.Dalamud.ManualInjectDelayMs;
        EnableHooks                                 = settings.Dalamud.Enabled;
        MinionInstallPath                           = settings.Minion.InstallPath ?? string.Empty;
        MinionId                                    = settings.Minion.Id          ?? string.Empty;
        MinionPassword                              = settings.Minion.Password    ?? string.Empty;
        MinionAttachDelayMs                         = settings.Minion.AttachDelayMS;
        MinionDetectResult                          = string.Empty;
        MinionCardSourceText                        = MinionCardSource.Load().SourceText;
        LaunchArgs                                  = settings.Game.AdditionalLaunchArgs ?? string.Empty;
        DpiAwarenessIndex                           = (int)settings.Game.DPIAwareness;
        VersionLabelText                            = $"XIVLauncher - v{AppUtil.GetAssemblyVersion()}";
        CommitLabelText                             = $"{AppUtil.GetGitHash()}";
        SpeedLimitMb                                = (decimal)settings.Patch.SpeedLimitBytes / BYTES_TO_MB;
        SelectedCredType                            = credentialService.CurrentCredType;

        ReplaceCompanionAppEntries(settings.CompanionApp.CompanionAppList ?? []);
        RefreshGamePathWarning(GamePath);
        _ = RefreshCredTypeOptionsAsync();
    }

    public async Task<bool> SaveToSettingsAsync()
    {
        if (string.Equals(GamePath,   PatchPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(WeGamePath, PatchPath, StringComparison.OrdinalIgnoreCase))
        {
            dialogService.ShowMessage
            (
                "游戏目录和补丁目录不能相同，请重新选择。",
                "XIVLauncher 错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
            return false;
        }

        if (!string.IsNullOrWhiteSpace(WeGamePath) &&
            (!WeGamePathValidator.IsValidGameRoot(WeGamePath) ||
             !WeGamePathValidator.IsValidSdologinDir(WeGamePathValidator.DeriveSdologinDir(WeGamePath))))
        {
            dialogService.ShowMessage
            (
                "未找到 WeGame 游戏标记或 sdologin.exe, 请重新选择游戏根目录。",
                "XIVLauncher 错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
            return false;
        }

        var internationalGamePath = InternationalGamePath.Trim();

        if (internationalGamePath.Length > 0)
        {
            var internationalError =
                string.Equals(internationalGamePath, GamePath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(internationalGamePath, WeGamePath, StringComparison.OrdinalIgnoreCase)
                    ? "国际服游戏目录不能与国服游戏目录相同，请重新选择。"
                    : string.Equals(internationalGamePath, PatchPath, StringComparison.OrdinalIgnoreCase)
                        ? "国际服游戏目录和补丁目录不能相同，请重新选择。"
                        : XIVLauncher.Game.International.InternationalGamePath.Describe
                            (XIVLauncher.Game.International.InternationalGamePath.Check(internationalGamePath));

            if (internationalError != null)
            {
                dialogService.ShowMessage
                (
                    internationalError,
                    "XIVLauncher 错误",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error
                );
                return false;
            }
        }

        var gamePath = !string.IsNullOrWhiteSpace(GamePath) ?
                           new DirectoryInfo(GamePath) :
                           null;
        var patchPath = !string.IsNullOrWhiteSpace(PatchPath) ?
                            new DirectoryInfo(PatchPath) :
                            null!;
        var companionAppEntries = CompanionAppEntries.ToList();
        var dpiAwareness        = (DPIAwareness)DpiAwarenessIndex;
        var speedLimitBytes     = (long)((SpeedLimitMb ?? 0) * BYTES_TO_MB);

        var requestedCredType   = SelectedCredType;
        var credTypeApplyResult = await accountService.ChangeCredTypeAsync(requestedCredType);

        if (!credTypeApplyResult.Succeeded)
        {
            SelectedCredType = credentialService.CurrentCredType;
            await RefreshCredTypeOptionsAsync();
            dialogService.ShowMessage
            (
                credTypeApplyResult.UserMessage ?? $"切换到 {requestedCredType.GetDisplayName()} 失败，请稍后重试。",
                "XIVLauncherCN (Soil)",
                MessageBoxButton.OK,
                MessageBoxImage.Warning,
                false,
                false
            );
            return false;
        }

        settingsStore.Update
        (settings =>
            {
                settings.Game.GamePath                                 = gamePath;
                settings.Game.PatchPath                                = patchPath;
                settings.CompanionApp.CompanionAppList                 = companionAppEntries;
                settings.Patch.AskBeforePatchInstall                   = AskBeforePatching;
                settings.Game.ExitLauncherWhenGameExit                 = ExitLauncherAfterGameExit;
                settings.Patch.KeepPatches                             = KeepPatches;
                settings.Login.AutoLoginToLastAccount                  = AutoLoginToLastAccount;
                settings.Login.RequireDeviceProfileSetupForNewLogin    = RequireDeviceProfileSetupForNewAccountLogin;
                settings.Login.RequireDeviceProfileSetupForQRCodeLogin = RequireDeviceProfileSetupForQRCodeLogin;
                settings.Dalamud.Enabled                               = EnableHooks;
                settings.Dalamud.InjectionDelayMS                      = DalamudInjectionDelayMs ?? 0;
                settings.Dalamud.ManualInjectDelayMs                   = ManualInjectDelayMs     ?? 0;
                settings.Dalamud.LoadMethod                            = DalamudLoadMethod.EntryPoint;
                settings.Game.AdditionalLaunchArgs                     = LaunchArgs;
                settings.Game.DPIAwareness                             = dpiAwareness;
                settings.Patch.SpeedLimitBytes                         = speedLimitBytes;
                settings.Game.WeGamePath = string.IsNullOrWhiteSpace(WeGamePath) ?
                                               null :
                                               new DirectoryInfo(WeGamePath);
                settings.Game.InternationalGamePath = internationalGamePath.Length == 0 ?
                                                          null :
                                                          new DirectoryInfo(internationalGamePath);
                settings.Account.CredType = credTypeApplyResult.AppliedCredType;

                var minionInstallPath = MinionInstallPath.Trim();
                var minionId          = MinionId.Trim();

                settings.Minion.InstallPath = string.IsNullOrEmpty(minionInstallPath) ? null : minionInstallPath;
                settings.Minion.Id          = string.IsNullOrEmpty(minionId) ? null : minionId;
                // 不做 Trim —— 密码可能就是以空白开头或结尾
                settings.Minion.Password      = string.IsNullOrEmpty(MinionPassword) ? null : MinionPassword;
                settings.Minion.AttachDelayMS = Math.Clamp(MinionAttachDelayMs ?? 0, 0, 120_000);
            }
        );

        SelectedCredType = credTypeApplyResult.AppliedCredType;

        SettingsSaved?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void InitializeCredTypeOptions() =>
        ReplaceCredTypeOptions(BuildCredTypeOptions(true));

    private async Task RefreshCredTypeOptionsAsync()
    {
        bool isWindowsHelloSupported;

        try
        {
            isWindowsHelloSupported = await credentialService.IsCredTypeSupportedAsync(CredType.WindowsHello);
        }
        catch
        {
            // ignored
            isWindowsHelloSupported = true;
        }

        ReplaceCredTypeOptions(BuildCredTypeOptions(isWindowsHelloSupported));

        if (!CredTypeOptions.Any(option => option.Value == SelectedCredType && option.IsEnabled))
            SelectedCredType = credentialService.CurrentCredType;
    }

    private void ReplaceCredTypeOptions
    (
        IEnumerable<CredTypeOptionItem> options
    )
    {
        CredTypeOptions.Clear();

        foreach (var option in options)
            CredTypeOptions.Add(option);

        SyncSelectedCredTypeOption(SelectedCredType);
    }

    private void SyncSelectedCredTypeOption
    (
        CredType credType
    )
    {
        var selectedOption = CredTypeOptions.FirstOrDefault(option => option.Value == credType);

        if (!EqualityComparer<CredTypeOptionItem?>.Default.Equals(SelectedCredTypeOption, selectedOption))
            SelectedCredTypeOption = selectedOption;
    }

    private static IReadOnlyList<CredTypeOptionItem> BuildCredTypeOptions
    (
        bool isWindowsHelloSupported
    ) =>
    [
        new(CredType.NoEncryption, "无加密（不推荐）", true),
        new(CredType.WindowsCredManager, "系统凭据管理器", true),
        new
        (
            CredType.WindowsHello,
            isWindowsHelloSupported ?
                "Windows Hello" :
                "Windows Hello（当前设备不可用）",
            isWindowsHelloSupported
        )
    ];

    private void ReplaceCompanionAppEntries
    (
        IEnumerable<CompanionAppEntry> entries
    )
    {
        CompanionAppEntries.Clear();
        foreach (var entry in entries)
            CompanionAppEntries.Add(entry);
    }

    private void RefreshGamePathWarning
    (
        string gamePath
    )
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(gamePath) && !GameHelpers.LetChoosePath(gamePath))
                GamePathWarningMessage = "请选择游戏根目录，不要直接选到 Game 或 boot 子目录";
            else
                GamePathWarningMessage = string.Empty;
        }
        catch
        {
            GamePathWarningMessage = string.Empty;
        }
    }

    public event EventHandler? SettingsSaved;

    public sealed record CredTypeOptionItem
    (
        CredType Value,
        string   Display,
        bool     IsEnabled
    );
}
