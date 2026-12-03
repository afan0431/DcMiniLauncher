using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Serilog;
using XIVLauncher.Account.DeviceProfiles;
using XIVLauncher.CatHost;
using XIVLauncher.Common;
using XIVLauncher.Common.Game;
using XIVLauncher.Common.Game.Exceptions;
using XIVLauncher.CompanionApp;
using XIVLauncher.Dalamud;
using XIVLauncher.GamePatchV3.Update;
using XIVLauncher.InGame;
using XIVLauncher.Login;
using XIVLauncher.Login.Channels;
using XIVLauncher.Login.Client;
using XIVLauncher.Login.Models;
using XIVLauncher.Minion;
using XIVLauncher.Support;
using XIVLauncher.Update;
using XIVLauncher.Windows.GameClientFiles;
using XIVLauncher.Windows.ViewModel.Main.Models;
using XIVLauncher.Windows.ViewModel.Main.Services;

namespace XIVLauncher.Windows.ViewModel.Main.Flows;

internal sealed class GameLaunchFlow
(
    MainWindowViewModel  vm,
    CompanionAppService  companionAppService,
    GameClientFileFlow   gameClientFileFlow,
    DalamudLaunchService dalamudLaunchService
)
{
    public async Task<FFXIVProcess?> StartGameAndCompanionApp
    (
        GameLaunchContext gameLaunchContext,
        bool              forceNoDalamud,
        bool              noThird,
        bool              noPlugins
    )
    {
        // 起游戏到写好守护记录之间不交接（Cat 工作台请交接时回 busy）; 必须在第一个 await 之前: 崩溃重开时调用方拿到返回的任务就结束它自己的「正在启动」
        using var starting = CatUiGuard.Current.BeginStarting();

        var loginResult = gameLaunchContext.LoginResult;
        var gamePath    = App.Settings.GetGamePath(gameLaunchContext.AccountType);

        // 点启动这一刻启动页上选的卡（连同当时显示的来源）
        var minionSelection = vm.InjectionOptions.Minion.CurrentSelection;

        if (gamePath?.Exists != true)
        {
            CustomMessageBox.Show("当前账号渠道的游戏目录无效, 请在设置中重新选择", "XIVLauncherCN (Soil)", MessageBoxButton.OK, MessageBoxImage.Error, parentWindow: vm.Window);
            return null;
        }

        SyncGameLaunchContextAreaFromAccount(gameLaunchContext);

        if (!await EnsureFreshSessionIdAsync(gameLaunchContext).ConfigureAwait(false))
            return null;

        var stopwatch = new Stopwatch();
        stopwatch.Start();
        var dalamudSession = dalamudLaunchService.CreateSession
        (
            gamePath,
            App.Settings.DalamudLoadMethod,
            (int)App.Settings.DalamudInjectionDelayMS,
            noPlugins,
            noThird
        );

        var dalamudOk = false;

        if (App.Settings.DalamudEnabled && !forceNoDalamud && dalamudLaunchService.EnsureCompatibility())
        {
            var (dalamudUpdateResult, dalamudUpdateErrorMessage) = dalamudLaunchService.TryUpdate(dalamudSession, gamePath, true);

            if (dalamudUpdateResult == DalamudPrepareResult.Failed && dalamudUpdateErrorMessage != null)
            {
                var continuationChoice = CustomMessageBox.Builder
                                                         .NewFrom($"{dalamudUpdateErrorMessage}\n点击确定将继续以不启用 Dalamud 的方式启动游戏")
                                                         .WithImage(MessageBoxImage.Warning)
                                                         .WithButtons(MessageBoxButton.OKCancel)
                                                         .WithShowHelpLinks()
                                                         .WithParentWindow(vm.Window)
                                                         .Show();

                if (continuationChoice != MessageBoxResult.OK)
                    return null;
            }

            dalamudOk = dalamudUpdateResult == DalamudPrepareResult.OK;
        }

        // 本次启动到底有哪个游戏内代理 —— 挂 Minion（F3）与游戏内跨大区走哪条路（F4）都看这个。
        // Dalamud 那一位用 dalamudOk 而不是设置值: 开关开着但兼容/更新没过时它并不会真的注入。
        gameLaunchContext.InGameAgents = (dalamudOk ? InGameAgents.Dalamud : InGameAgents.None)
                                        | (App.Settings.MinionAttachEnabled ? InGameAgents.Minion : InGameAgents.None);

        Log.Information("[GameLaunch] 本次启动的游戏内代理: {InGameAgents}", gameLaunchContext.InGameAgents);

        var dotnetRuntimePath = App.Dalamud.Updater.Runtime;
        stopwatch.Stop();

        if (stopwatch.Elapsed > TimeSpan.FromMinutes(5))
        {
            CustomMessageBox.Show("会话已过期,请重新登录", "XIVLauncherCN (Soil)", MessageBoxButton.OK, MessageBoxImage.Exclamation, parentWindow: vm.Window);
            return null;
        }

        Process? StartGame
        (
            GameStartRequest request
        )
        {
            Log.Information($"Game Exe:{request.ExePath}");

            if (dalamudOk)
            {
                var compat = "RunAsInvoker ";
                compat += request.DpiAwareness switch
                {
                    DPIAwareness.Aware   => "HighDPIAware",
                    DPIAwareness.Unaware => "DPIUnaware",
                    _                    => throw new ArgumentOutOfRangeException()
                };
                request.Environment.Add("__COMPAT_LAYER", compat);

                var prevDalamudRuntime = Environment.GetEnvironmentVariable("DALAMUD_RUNTIME");
                if (string.IsNullOrWhiteSpace(prevDalamudRuntime))
                    request.Environment.Add("DALAMUD_RUNTIME", dotnetRuntimePath.FullName);

                var prevDotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
                if (string.IsNullOrWhiteSpace(prevDotnetRoot))
                    request.Environment.Add("DOTNET_ROOT", dotnetRuntimePath.FullName);

                var prevDotnetLookup = Environment.GetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP");
                if (string.IsNullOrWhiteSpace(prevDotnetLookup))
                    request.Environment.Add("DOTNET_MULTILEVEL_LOOKUP", "0");

                return dalamudSession.LaunchGame(new FileInfo(request.ExePath), request.Arguments, request.Environment);
            }

            return NativeAclFix.LaunchGame
            (
                request.WorkingDirectory,
                request.ExePath,
                request.Arguments,
                request.Environment,
                request.DpiAwareness,
                process =>
                {
                    var argFix = new GameArgumentInterop.Fixer(process);
                    argFix.Fix();
                }
            );
        }

        // We won't do any sanity checks here anymore, since that should be handled in StartLogin
        var launched = vm.Launcher.LaunchGame
        (
            StartGame,
            loginResult.OAuthLogin!.SessionID,
            loginResult.OAuthLogin!.SndaID,
            gameLaunchContext.DcTravelPort,
            gameLaunchContext.Area.AreaID,
            gameLaunchContext.Area.AreaLobby,
            gameLaunchContext.Area.AreaGM,
            gameLaunchContext.Area.AreaConfigUpload,
            Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(gameLaunchContext.Areas))),
            App.Settings.AdditionalLaunchArgs,
            gamePath,
            App.Settings.EncryptArgumentsV2,
            App.Settings.DPIAwareness
        );

        Troubleshooting.LogTroubleshooting(gamePath);

        if (launched == null)
        {
            Log.Information("游戏进程为空");
            vm.IsLoggingIn = false;
            return null;
        }

        // 守着这个游戏直到它退出; 期间别的启动器不应用更新（更新会把本进程结束）
        using var gameGuard = GameGuardPresence.Hold();

        CompanionAppManager? companionAppManager = null;

        try
        {
            companionAppManager = companionAppService.StartCompanionApps(launched.ProcessID);
        }
        catch (Exception ex)
        {
            CustomMessageBox.Builder
                            .NewFrom(ex, "CompanionApps")
                            .WithAppendText("\n\n")
                            .WithAppendText("这可能由杀毒软件引起, 请检查日志并添加必要的排除项")
                            .WithParentWindow(vm.Window)
                            .Show();

            vm.IsLoggingIn = false;
        }

        CatMinionLaunch? attachedMinion = null;

        // 国服游戏一律注入自家模块（所有角色共用一套游戏配置在里面, 是否生效只看本机 machine.json）: 后台等窗口注上, 不等挂 Minion,
        // 赶在进入角色读配置之前。挂 Minion 的按完整模式（下面的自检照旧）, 其它按只读模式, 游戏的行为与没注入时一样
        StartModuleInjection(launched, CatModuleInjection.ReadOnlyForLaunch(false, gameLaunchContext.InGameAgents.HasFlag(InGameAgents.Minion)));

        if (gameLaunchContext.InGameAgents.HasFlag(InGameAgents.Minion))
            attachedMinion = await AttachMinionAsync(launched, gamePath, dalamudOk, minionSelection).ConfigureAwait(false);

        // F4: 登记这个客户端, 好让外部触发（bot 的 HTTP 请求 / 游戏内 UI）能找到它;
        //     端口一并落盘 —— 游戏内 UI 读不到 XL.DcTraveler 那个游戏参数
        RunningGameRegistry.Register(launched.UnderlyingProcess, gameLaunchContext.InGameAgents, gameLaunchContext.DcTravelPort);

        // F4: 只要挂了 Minion 就注入自家模块 —— 「只 Minion」和「都注」两种模式都要能用。
        // 「都注」时与 Dalamud 共存: 我们换的是 Framework 虚表里的 Tick 项, 随后照常调原函数,
        // Dalamud 装在函数体上的 inline hook 仍在链上, 两边不冲突。
        if (gameLaunchContext.InGameAgents.HasFlag(InGameAgents.Minion))
            await RunMiniModuleGateAsync(launched).ConfigureAwait(false);

        // 写守护记录、开交接通道: Cat 工作台更新启动器时可以请本进程把游戏交给它的无界面副本守护
        await CatUiGuard.Current.EnterAsync(NewUiGuardGame(gameLaunchContext, launched, dalamudOk, forceNoDalamud, noThird, noPlugins, attachedMinion))
                        .ConfigureAwait(false);
        starting.Dispose();

        Log.Debug("等待游戏进程退出");

        var handedOff = false;

        try
        {
            if (dalamudOk)
            {
                await vm.Launcher.RestartMonitor
                        .MonitorAsync
                        (
                            launched,
                            new RestartMonitor.RestartOptions
                            (
                                forceNoDalamud,
                                noThird,
                                noPlugins
                            ),
                            options =>
                            {
                                // 崩溃处理器要求重开: 旧游戏先结束守护（重开的游戏另写记录）, 期间按「正在启动」不交接;
                                // 本进程已交接时不在这里重开
                                using var restarting = CatUiGuard.Current.BeginStarting();

                                if (!CatUiGuard.Current.Leave(launched.ProcessID))
                                    return Task.FromResult<FFXIVProcess?>(null);

                                return StartGameAndCompanionApp
                                (
                                    gameLaunchContext,
                                    options.ForceNoDalamud,
                                    options.NoThirdPlugins,
                                    options.NoPlugins
                                );
                            },
                            vm.LoginFlow.LoginCancellationToken
                        )
                        .ConfigureAwait(false);
            }
            else
                await Task.Run(() => launched.UnderlyingProcess.WaitForExit()).ConfigureAwait(false);
        }
        finally
        {
            // 已交接: 游戏、伴随程序、登记、占用记录都留给接管的进程
            handedOff = !CatUiGuard.Current.Leave(launched.ProcessID);

            if (!handedOff)
                companionAppService.StopCompanionApps(launched.ProcessID, companionAppManager);
        }

        // 已交接: 本进程马上以交接退出码退出, 不再做任何收尾
        if (handedOff)
            await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);

        RunningGameRegistry.Unregister(launched.ProcessID);

        // 退出码是事后判断「玩家自己关的」还是「闪退」的唯一线索, 打成 Info 方便排查
        Log.Information("游戏进程已退出 (PID={ProcessID}, ExitCode=0x{ExitCode:X8})", launched.ProcessID, (uint)launched.ExitCode);

        // 告诉 MINIONAPP 这一行停机了, 否则它会转成「排队开始」并过一分钟自己拉个新客户端
        try
        {
            MinionAppStatusReporter.ReportStopped(launched.ProcessID);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Minion] 补报 Minion 停机失败");
        }

        return launched;
    }

    /// <summary>
    ///     起完游戏后把启动页选中的 Minion 卡挂到游戏进程上（F3）。卡来自本机 Cat 工作台的卡文件或 MINIONAPP 的 Accounts.json（见 <see cref="MinionCardSource" />）,
    ///     与 Cat 上号走同一套预占、挂载和占用记录。挂不上只提示, 不影响已经在跑的游戏。返回挂上的卡, 没挂上返回 null。
    ///     ⚠ 判据纪律: launcher 自报 "Attaching Successfull" 不算数, bot 有没有真跑看游戏内 overlay / 新 bot 日志。
    /// </summary>
    private async Task<CatMinionLaunch?> AttachMinionAsync(FFXIVProcess launched, DirectoryInfo gamePath, bool dalamudInjected, MinionSelection selection)
    {
        var process  = launched.UnderlyingProcess;
        var reserved = false;
        var ok       = false;

        CatMinionLaunch? minion = null;

        try
        {
            // 界面版只起国服游戏
            (minion, var error) = MinionCardSource.Resolve
            (
                MinionCardSource.Load(),
                selection,
                App.Settings.MinionId,
                App.Settings.MinionPassword,
                MinionCards.VARIANT_CN,
                MinionAccounts.ConfiguredCnGameRoots()
            );

            if (minion == null)
            {
                ShowMinionFailure(error ?? "没有可用的 Minion 卡");
                return null;
            }

            var accountName = App.AccountManager.CurrentAccount?.UserName ?? string.Empty;

            (var reserveError, reserved) = await CatMinionReservations.ReserveAsync(minion, process, accountName, SafeProcessStartedAt).ConfigureAwait(false);

            if (reserveError is { } failure)
            {
                ShowMinionFailure(failure.Code == CatCodes.ALREADY_ATTACHED ? "这张卡已挂在本机另一个游戏上" : failure.Message);
                return null;
            }

            var result = await MinionAttacher.AttachAsync
                               (
                                   minion,
                                   process,
                                   gamePath,
                                   dalamudInjected,
                                   accountName,
                                   vm.LoginFlow.LoginCancellationToken
                               ).ConfigureAwait(false);

            ok = result.Ok;

            if (!ok)
                ShowMinionFailure(result.Error ?? "MinionLauncher 没有挂上");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Minion] 挂载时发生未处理异常");

            CustomMessageBox.Builder
                            .NewFrom(ex, "Minion")
                            .WithAppendText("\n\n挂载 Minion 时发生错误, 游戏已经启动, 不受影响")
                            .WithParentWindow(vm.Window)
                            .Show();
        }
        finally
        {
            // 没挂上就撤掉预占, 别让这张卡一直显示被占用
            if (reserved && !ok)
                MinionOccupancy.Delete(launched.ProcessID);
        }

        return ok ? minion : null;
    }

    /// <summary>
    ///     这个游戏交给 <see cref="CatUiGuard" /> 的守护信息: 与无界面启动同一格式的守护记录（操作号为 null）,
    ///     交接时现取的登录凭证（登录后续期过的 TGT）与跨区网页会话
    /// </summary>
    private CatUiGuardGame NewUiGuardGame
    (
        GameLaunchContext gameLaunchContext,
        FFXIVProcess      launched,
        bool              dalamudOk,
        bool              forceNoDalamud,
        bool              noThird,
        bool              noPlugins,
        CatMinionLaunch?  minion
    )
    {
        var process  = launched.UnderlyingProcess;
        var userName = App.AccountManager.CurrentAccount?.UserName ?? string.Empty;
        var dcTravel = vm.DCTravelRuntimeService;

        return new CatUiGuardGame
        {
            Process = process,
            Record = new GameRecord
            {
                Pid                       = launched.ProcessID,
                ProcessStartedAt          = SafeProcessStartedAt(process),
                OperationId               = null,
                Channel                   = gameLaunchContext.AccountType == XIVAccountType.WeGame ? GameRecordChannels.WE_GAME : GameRecordChannels.SDO,
                AccountName               = userName,
                AccountUserName           = userName,
                AreaName                  = gameLaunchContext.Area.AreaName,
                Dalamud                   = dalamudOk,
                DalamudRequested          = App.Settings.DalamudEnabled,
                RestartNoDalamud          = forceNoDalamud,
                RestartNoThirdPlugins     = noThird,
                RestartNoPlugins          = noPlugins,
                DcTravelPort              = gameLaunchContext.DcTravelPort,
                SndaId                    = gameLaunchContext.LoginResult.OAuthLogin?.SndaID,
                MinionFingerprint         = minion?.Fingerprint,
                MinionVariant             = minion?.Variant,
                CrashDialogTimeoutSeconds = CatProtocol.DEFAULT_CRASH_DIALOG_TIMEOUT_SECONDS,
                GuardPid                  = Environment.ProcessId,
                GuardStartedAt            = GameRecordWriter.SelfStartedAt,
                UpdatedAt                 = DateTimeOffset.UtcNow
            },
            Credentials     = () => (gameLaunchContext.LoginResult.OAuthLogin?.TGT, gameLaunchContext.LoginResult.OAuthLogin?.Guid),
            TravelSession   = () => dcTravel.Client.TryGetNSessionId(),
            TravelListening = () => dcTravel.Listener != null
        };
    }

    private void ShowMinionFailure(string error)
    {
        Log.Error("[Minion] 挂载失败: {Error}", error);

        CustomMessageBox.Builder
                        .NewFrom($"挂载 Minion 失败\n\n{error}")
                        .WithImage(MessageBoxImage.Warning)
                        .WithAppendText("\n\n游戏已经启动, 不受影响")
                        .WithParentWindow(vm.Window)
                        .Show();
    }

    /// <summary>
    ///     游戏进程创建时间; 读不到时用当前时间近似
    /// </summary>
    private static DateTimeOffset SafeProcessStartedAt(Process process)
    {
        try
        {
            return MinionOccupancy.GetProcessStartedAt(process);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Minion] 读取游戏进程创建时间失败, 用当前时间代替");
            return DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
    }

    /// <summary>
    ///     后台等游戏窗口出现后注入自家的游戏内模块（已在就不动）。模块文件不在就安静跳过; 没注成只记日志, 绝不影响已经在跑的游戏
    /// </summary>
    private void StartModuleInjection(FFXIVProcess launched, bool readOnly)
    {
        if (!MiniModuleInjector.ModulePath.Exists)
            return;

        // 不跟登录流程的取消走: 游戏起来以后取消登录不该影响注入; 游戏退出或等窗口超时就结束
        var target = new CatProcessModuleTarget(launched.UnderlyingProcess);

        _ = Task.Run
        (async () =>
            {
                try
                {
                    if (await CatModuleInjection.InjectWhenReadyAsync(target, readOnly, false, null, CancellationToken.None).ConfigureAwait(false) is { } error)
                        Log.Warning("[MiniModule] 没有注入游戏内模块: {Error}", error);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[MiniModule] 注入游戏内模块出错（游戏不受影响）");
                }
            }
        );
    }

    /// <summary>
    ///     注入自家的游戏内模块并跑一次生死闸自检（F4）。
    ///     模块文件不在（还没跑 build.ps1 / 发布里没带）就安静跳过, 绝不影响已经在跑的游戏。
    /// </summary>
    private async Task RunMiniModuleGateAsync(FFXIVProcess launched)
    {
        if (!MiniModuleInjector.ModulePath.Exists)
        {
            Log.Debug("[MiniModule] 没有 {Module}, 跳过", MiniModuleInjector.MODULE_FILE_NAME);
            return;
        }

        try
        {
            await MiniModuleGate.RunAsync(launched.UnderlyingProcess, vm.LoginFlow.LoginCancellationToken)
                                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[MiniModule] 自检时发生未处理异常（游戏不受影响）");
        }
    }

    /// <summary>
    ///     启动游戏前实时换取一张全新的 session ticket。
    ///     ticket 单次有效且与登录时所连大区绑定，游戏外跨大区或进程重启后旧 ticket 会失效，
    ///     因此每次启动都必须用持久 TGT 现取，而非复用上次启动缓存的值。
    /// </summary>
    private async Task<bool> EnsureFreshSessionIdAsync
    (
        GameLaunchContext gameLaunchContext
    )
    {
        var oauthLogin = gameLaunchContext.LoginResult.OAuthLogin;
        if (oauthLogin == null)
            return true;

        if (!string.IsNullOrEmpty(oauthLogin.TGT) && !string.IsNullOrEmpty(oauthLogin.Guid))
        {
            try
            {
                var deviceProfile = oauthLogin.DeviceProfile ?? FakeMachineInfo.CreateSnapshot();
                var loginCtx      = new LoginChannelContext(deviceProfile);
                oauthLogin.SessionID = await loginCtx.GetSessionIdAsync(oauthLogin.TGT, oauthLogin.Guid).ConfigureAwait(false);
                Log.Information("[MainWindow] 已通过 TGT 实时获取 session ticket: {SessionID}", oauthLogin.SessionID[..Math.Min(8, oauthLogin.SessionID.Length)]);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[MainWindow] 通过 TGT 获取 session ticket 失败，登录可能已过期");
                CustomMessageBox.Show
                (
                    "登录会话已过期，请重新登录",
                    "XIVLauncherCN (Soil)",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error,
                    parentWindow: vm.Window
                );
                return false;
            }
        }

        if (string.IsNullOrEmpty(oauthLogin.SessionID))
        {
            Log.Error("[MainWindow] SessionID 为空且无法通过 TGT 获取，取消登录");
            CustomMessageBox.Show
            (
                "登录异常: SessionID 为空",
                "XIVLauncherCN (Soil)",
                MessageBoxButton.OK,
                MessageBoxImage.Error,
                showOfficialLauncher: true,
                parentWindow: vm.Window
            );
            return false;
        }

        return true;
    }

    private static void SyncGameLaunchContextAreaFromAccount
    (
        GameLaunchContext gameLaunchContext
    )
    {
        var account = App.AccountManager.CurrentAccount;
        if (account?.AreaName == null)
            return;

        if (string.Equals
            (
                account.AreaName,
                gameLaunchContext.Area.AreaName,
                StringComparison.Ordinal
            ))
            return;

        var matched = gameLaunchContext.Areas.FirstOrDefault
        (a =>
             string.Equals
             (
                 a.AreaName,
                 account.AreaName,
                 StringComparison.Ordinal
             )
        );

        if (matched != null)
        {
            gameLaunchContext.Area = matched;
            Log.Information
            (
                "[DCTravel] 启动前检测到大区与账号不同步，已更新为 \"{AreaName}\" (ID={AreaID})",
                account.AreaName,
                matched.AreaID
            );
        }
        else
        {
            Log.Warning
            (
                "[DCTravel] 启动前检测到大区与账号不同步 (账号: \"{AccountArea}\", 上下文: \"{ContextArea}\")，但无法在大区列表中找到匹配项",
                account.AreaName,
                gameLaunchContext.Area.AreaName
            );
        }
    }

    public void FakeStartGame()
    {
        if (vm.Window.Dispatcher != Dispatcher.CurrentDispatcher)
        {
            vm.Window.Dispatcher.Invoke(FakeStartGame);
            return;
        }

        Task.Run
        (() => StartGameAndCompanionApp
         (
             new GameLaunchContext
             (
                 new LoginResult
                 {
                     OAuthLogin = new OAuthLoginResult
                     {
                         MaxExpansion  = 5,
                         Playable      = true,
                         Region        = 0,
                         SessionID     = "0",
                         TermsAccepted = true,
                         SndaID        = "114514"
                     },
                     State    = LoginState.Ok,
                     UniqueID = "0"
                 },
                 vm.LoginPage.Area!,
                 vm.LoginPage.LoginAreas,
                 XIVAccountType.Sdo
             ),
             false,
             false,
             false
         )
        ).ConfigureAwait(false);
    }

    /// <summary>
    ///     从 Dashboard 启动游戏: 补丁前置检查 + while(true) 启动重启循环。
    /// </summary>
    public async Task<bool> LaunchGameWithRetryLoop
    (
        GameLaunchContext gameLaunchContext,
        LoginAfterAction  action
    )
    {
        var loginResult = gameLaunchContext.LoginResult;
        var gamePath    = App.Settings.GetGamePath(gameLaunchContext.AccountType);

        if (gamePath?.Exists != true)
        {
            CustomMessageBox.Show("当前账号渠道的游戏目录无效, 请在设置中重新选择", "XIVLauncherCN (Soil)", MessageBoxButton.OK, MessageBoxImage.Error, parentWindow: vm.Window);
            return false;
        }

        if (CustomMessageBox.AssertOrShowError
            (
                loginResult.State == LoginState.Ok,
                "LaunchGameWithRetryLoop: loginResult.State should have been LoginState.Ok",
                parentWindow: vm.Window
            ))
            return false;

        // 在启动游戏前检查是否有待安装的补丁
        try
        {
            var checkResult = await GameUpdater.Check
                              (
                                  gamePath,
                                  false,
                                  CancellationToken.None
                              ).ConfigureAwait(false);

            if (checkResult.NeedsUpdate)
            {
                if (!ConfirmGamePatchInstall())
                    return false;

                if (!await InstallGamePatchAsync(false).ConfigureAwait(false))
                {
                    Log.Error("patchSuccess != true");
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[MainWindow] 启动前补丁检查失败");
            CustomMessageBox.Builder
                            .NewFrom(ex, "启动前补丁检查")
                            .WithAppendText("\n\n检查游戏更新时发生错误，请稍后重试")
                            .WithParentWindow(vm.Window)
                            .Show();
            return false;
        }

        vm.Hide();

        while (true)
        {
            List<Exception> exceptions = [];

            try
            {
                var oauthLogin = loginResult.OAuthLogin;

                if (oauthLogin == null || string.IsNullOrEmpty(oauthLogin.SndaID))
                {
                    Log.Error("[MainWindow] SNDAID 为空，取消登录");
                    CustomMessageBox.Show
                    (
                        "登录异常: SNDAID 为空",
                        "XIVLauncherCN (Soil)",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error,
                        showOfficialLauncher: true,
                        parentWindow: vm.Window
                    );
                    return false;
                }

                using var process = await StartGameAndCompanionApp
                                    (
                                        gameLaunchContext,
                                        action == LoginAfterAction.StartWithoutDalamud,
                                        action == LoginAfterAction.StartWithoutThird,
                                        action == LoginAfterAction.StartWithoutPlugins
                                    ).ConfigureAwait(false);

                if (process == null)
                    return false;

                // 正常退出 / 重启
                if (process.ExitCode is not (0 or 0x12345678) && App.Settings.TreatNonZeroExitCodeAsFailure)
                {
                    var message = new CustomMessageBox.Builder()
                                  .WithTextFormatted
                                  (
                                      "游戏异常退出, 是否尝试重新启动?\n\n退出码: 0x{0:X8}",
                                      (uint)process.ExitCode
                                  )
                                  .WithImage(MessageBoxImage.Exclamation)
                                  .WithShowHelpLinks()
                                  .WithShowDiscordLink()
                                  .WithShowNewGitHubIssue()
                                  .WithButtons(MessageBoxButton.YesNoCancel)
                                  .WithDefaultResult(MessageBoxResult.Yes)
                                  .WithCancelResult(MessageBoxResult.No)
                                  .WithYesButtonText("重启")
                                  .WithNoButtonText("关闭")
                                  .WithCancelButtonText("不再询问")
                                  .WithParentWindow(vm.Window)
                                  .Show();

                    switch (message)
                    {
                        case MessageBoxResult.Yes:
                            continue;

                        case MessageBoxResult.No:
                            break;

                        case MessageBoxResult.Cancel:
                            App.Settings.TreatNonZeroExitCodeAsFailure = false;
                            break;
                    }
                }

                return true;
            }
            catch (AggregateException ex)
            {
                Log.Error(ex, "[MainWindow] 尝试处理登录结果时出现一个或多个异常");

                var innerException = ex.Flatten().InnerException;
                if (innerException != null)
                    exceptions.Add(innerException);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[MainWindow] 尝试处理登录结果时出现异常");

                exceptions.Add(ex);
            }

            var builder = new CustomMessageBox.Builder()
                          .WithImage(MessageBoxImage.Error)
                          .WithShowHelpLinks()
                          .WithShowDiscordLink()
                          .WithShowNewGitHubIssue()
                          .WithButtons(MessageBoxButton.YesNo)
                          .WithDefaultResult(MessageBoxResult.No)
                          .WithCancelResult(MessageBoxResult.No)
                          .WithYesButtonText("重试")
                          .WithNoButtonText("关闭")
                          .WithParentWindow(vm.Window);

            List<string>  summaries    = [];
            List<string>  actionables  = [];
            List<string?> descriptions = [];

            foreach (var exception in exceptions)
            {
                switch (exception)
                {
                    case DalamudRunnerException:
                    case GameExitedException:
                        var count = 0;

                        foreach (var processName in new[] { "ffxiv_dx11", "ffxiv" })
                        {
                            foreach (var process in Process.GetProcessesByName(processName))
                            {
                                count++;
                                process.Dispose();
                            }
                        }

                        if (count >= 2)
                        {
                            summaries.Add("默认情况下无法启动两个以上游戏进程");
                            actionables.Add($"请检查是否存在尚未正常关闭的游戏进程 (当前: {count})");
                            descriptions.Add(null);

                            builder.WithButtons(MessageBoxButton.YesNoCancel)
                                   .WithDefaultResult(MessageBoxResult.Yes)
                                   .WithCancelButtonText("终止后重试");
                        }
                        else
                        {
                            summaries.Add("XIVLauncher 无法正确启动游戏");
                            descriptions.Add(null);
                        }

                        builder.WithShowNewGitHubIssue(false);

                        break;

                    case TimeoutException:
                        summaries.Add("游戏启动超时");
                        descriptions.Add(null);
                        break;

                    case BinaryNotPresentException:
                        summaries.Add("找不到游戏可执行文件");
                        actionables.Add("可能需要重新安装游戏");
                        descriptions.Add(null);
                        break;

                    case IOException:
                        summaries.Add("无法找到游戏文件");
                        summaries.Add("请检查游戏路径设置情况");
                        descriptions.Add(exception.ToString());
                        descriptions.Add(exception.ToString());
                        break;

                    case Win32Exception win32Exception:
                        summaries.Add($"未知错误 (0x{(uint)win32Exception.HResult:X8}: {win32Exception.Message})");
                        descriptions.Add(exception.ToString());
                        break;

                    default:
                        summaries.Add($"未知错误 ({exception.Message})");
                        descriptions.Add(exception.ToString());
                        break;
                }
            }

            if (exceptions.Count == 1)
            {
                var summary     = summaries.ElementAtOrDefault(0) ?? "发生了未知错误";
                var actionable  = actionables.ElementAtOrDefault(0);
                var description = descriptions.ElementAtOrDefault(0) ?? string.Empty;
                var text = string.IsNullOrWhiteSpace(actionable) ?
                               summary :
                               $"{summary}\n\n{actionable}";

                builder.WithText(text)
                       .WithDescription(description);
            }
            else
            {
                builder.WithText("发生了多个错误");

                for (var i = 0; i < summaries.Count; i++)
                {
                    var summary     = summaries[i];
                    var actionable  = actionables.ElementAtOrDefault(i);
                    var description = descriptions.ElementAtOrDefault(i);

                    builder.WithAppendText($"\n{i + 1}. {summary}");

                    if (!string.IsNullOrWhiteSpace(actionable))
                        builder.WithAppendText($"\n    => {actionable}");
                    if (string.IsNullOrWhiteSpace(description))
                        continue;
                    builder.WithAppendDescription($"########## 异常 {i + 1} ##########\n{description}\n\n");
                }
            }

            if (descriptions.Any(x => x != null))
                builder.WithAppendSettingsDescription("Login");

            switch (builder.Show())
            {
                case MessageBoxResult.Yes:
                    continue;

                case MessageBoxResult.No:
                    return false;

                case MessageBoxResult.Cancel:
                    for (var pass = 0; pass < 8; pass++)
                    {
                        var allKilled = true;

                        foreach (var processName in new[] { "ffxiv_dx11", "ffxiv" })
                        {
                            foreach (var process in Process.GetProcessesByName(processName))
                            {
                                allKilled = false;

                                try
                                {
                                    process.Kill();
                                }
                                catch (Exception ex2)
                                {
                                    Log.Warning(ex2, "结束进程失败 (PID={0}, name={1})", process.Id, process.ProcessName);
                                }
                                finally
                                {
                                    process.Dispose();
                                }
                            }
                        }

                        if (allKilled)
                            break;
                    }

                    Task.Delay(1000).Wait();
                    continue;
            }
        }
    }

    #region 补丁

    private bool ConfirmGamePatchInstall()
    {
        if (!App.Settings.AskBeforePatchInstall)
            return true;

        var selfPatchAsk = CustomMessageBox.Show
        (
            "检测到新的游戏补丁\n是否下载更新文件并安装?",
            "XIVLauncherCN (Soil)",
            MessageBoxButton.YesNo,
            parentWindow: vm.Window
        );

        return selfPatchAsk != MessageBoxResult.No;
    }

    public async Task<bool> InstallGamePatchAsync
    (
        bool confirmInstallation
    )
    {
        if (confirmInstallation && !ConfirmGamePatchInstall())
            return false;

        await vm.GameUpdateMonitor.BeginUpdateAsync().ConfigureAwait(false);
        var succeeded = false;

        try
        {
            var accountType = vm.CurrentGameLaunchContext?.AccountType ??
                              vm.AccountManager.CurrentAccount?.AccountType ?? vm.LoginPage.LoginTypeOption.LoginType.ToAccountType(XIVAccountType.Sdo);
            var result = await gameClientFileFlow.RunAsync(GameClientFileTaskKind.Update, accountType).ConfigureAwait(false);
            succeeded = result.Status == GameClientFileTaskResultStatus.Success;

            if (succeeded)
                vm.Window.Dispatcher.Invoke(vm.DashboardFlow.RefreshGameVersion);

            return succeeded;
        }
        finally
        {
            vm.GameUpdateMonitor.CompleteUpdate(succeeded);
        }
    }

    #endregion
}
