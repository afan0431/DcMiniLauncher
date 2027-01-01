using System.Diagnostics;
using System.IO;
using System.Windows;
using Serilog;
using XIVLauncher.Accounts;
using XIVLauncher.Application.GameLaunch;
using XIVLauncher.Game;
using XIVLauncher.InGame;
using XIVLauncher.Login.Models;
using XIVLauncher.Minion;
using XIVLauncher.Settings;
using XIVLauncher.Update;
using XIVLauncher.Windows.Services;
using XIVLauncher.Windows.ViewModel.Main;

namespace XIVLauncher.CatHost;

/// <summary>
///     界面版启动游戏时本程序加的那几步: 注入游戏内模块、挂启动页选中的 Minion 卡、登记客户端、
///     写守护记录并开交接通道, 游戏退出后撤登记并向 MINIONAPP 报停机
/// </summary>
internal sealed class UiGameLaunchExtension
(
    ISettingsStore            settingsStore,
    IAccountService           accountService,
    InjectionOptionsViewModel injectionOptions,
    IDialogService            dialogService
) : IGameLaunchExtension
{
    private readonly ISettingsStore            settingsStore    = settingsStore;
    private readonly IAccountService           accountService   = accountService;
    private readonly InjectionOptionsViewModel injectionOptions = injectionOptions;
    private readonly IDialogService            dialogService    = dialogService;

    /// <summary>崩溃重开时旧游戏那次会话留给下一次会话的占用, 重开期间不松手</summary>
    private IDisposable? restartGuard;

    /// <inheritdoc />
    public IGameLaunchSession Begin(GameLaunchContext context) =>
        new Session(this, context);

    private sealed class Session : IGameLaunchSession
    {
        private readonly UiGameLaunchExtension owner;
        private readonly GameLaunchContext     context;
        private readonly MinionSelection       minionSelection;

        private IDisposable? starting;
        private IDisposable? gameGuard;

        public Session(UiGameLaunchExtension owner, GameLaunchContext context)
        {
            this.owner   = owner;
            this.context = context;

            // 起游戏到写好守护记录之间不交接（Cat 工作台请交接时回 busy）
            starting = CatUiGuard.Current.BeginStarting();

            gameGuard = Interlocked.Exchange(ref owner.restartGuard, null);

            // 点启动这一刻启动页上选的卡（连同当时显示的来源）
            minionSelection = owner.injectionOptions.Minion.CurrentSelection;
        }

        /// <inheritdoc />
        public async Task OnGameStartedAsync(GameLaunchStarted started, CancellationToken cancellationToken)
        {
            var launched = started.Process;

            // 本次启动到底有哪个游戏内代理。Dalamud 那一位看是否真的注入了: 开关开着但兼容或更新没过时它并不会注入
            context.InGameAgents = (started.DalamudInjected ? InGameAgents.Dalamud : InGameAgents.None)
                                   | (owner.settingsStore.Settings.Minion.AttachEnabled ? InGameAgents.Minion : InGameAgents.None);

            Log.Information("[GameLaunch] 本次启动的游戏内代理: {InGameAgents}", context.InGameAgents);

            // 守着这个游戏直到它退出; 期间别的启动器不应用更新（更新会把本进程结束）
            gameGuard ??= GameGuardPresence.Hold();

            var withMinion = context.InGameAgents.HasFlag(InGameAgents.Minion);

            CatMinionLaunch? attachedMinion = null;

            // 国服游戏一律注入自家模块（所有角色共用一套游戏配置在里面, 是否生效只看本机 machine.json）: 后台等窗口注上, 不等挂 Minion,
            // 赶在进入角色读配置之前。挂 Minion 的按完整模式, 其它按只读模式, 游戏的行为与没注入时一样
            StartModuleInjection(launched, CatModuleInjection.ReadOnlyForLaunch(false, withMinion));

            if (withMinion)
                attachedMinion = await AttachMinionAsync(launched, started.GamePath, started.DalamudInjected, cancellationToken).ConfigureAwait(false);

            // 登记这个客户端（界面版不开本机接口, 不落端口文件）
            RunningGameRegistry.Register(launched.UnderlyingProcess, context.InGameAgents);

            // 挂了 Minion 就对自家模块做一次自检。与 Dalamud 共存: 换的是 Framework 虚表里的 Tick 项, 随后照常调原函数
            if (withMinion)
                await RunMiniModuleGateAsync(launched, cancellationToken).ConfigureAwait(false);

            // 写守护记录、开交接通道: Cat 工作台更新启动器时可以请本进程把游戏交给它的无界面副本守护
            await CatUiGuard.Current.EnterAsync(NewUiGuardGame(started, attachedMinion)).ConfigureAwait(false);

            starting?.Dispose();
            starting = null;
        }

        /// <inheritdoc />
        public IDisposable BeginRestart(FFXIVProcess exited, out bool canRestart)
        {
            // 旧游戏先结束守护（重开的游戏另写记录）, 期间按「正在启动」不交接; 本进程已交接时不重开
            var restarting = CatUiGuard.Current.BeginStarting();

            canRestart = CatUiGuard.Current.Leave(exited.ProcessID);

            if (canRestart)
                Interlocked.Exchange(ref owner.restartGuard, GameGuardPresence.Hold())?.Dispose();

            return restarting;
        }

        /// <inheritdoc />
        public bool Release(FFXIVProcess game) =>
            CatUiGuard.Current.Leave(game.ProcessID);

        /// <inheritdoc />
        public async Task OnGameExitedAsync(FFXIVProcess game, bool owned)
        {
            // 已交接: 游戏、伴随程序、登记、占用记录都留给接管的进程, 本进程马上以交接退出码退出, 不再做任何收尾
            if (!owned)
                await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);

            RunningGameRegistry.Unregister(game.ProcessID);

            // 退出码是事后判断「玩家自己关的」还是「闪退」的唯一线索
            Log.Information("游戏进程已退出 (PID={ProcessID}, ExitCode=0x{ExitCode:X8})", game.ProcessID, (uint)game.ExitCode);

            // 告诉 MINIONAPP 这一行停机了, 否则它会转成「排队开始」并过一分钟自己拉个新客户端
            try
            {
                MinionAppStatusReporter.ReportStopped(game.ProcessID);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Minion] 补报 Minion 停机失败");
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            starting?.Dispose();
            gameGuard?.Dispose();
        }

        /// <summary>
        ///     把启动页选中的 Minion 卡挂到游戏进程上。卡来自本机 Cat 工作台的卡文件或 MINIONAPP 的 Accounts.json,
        ///     与 Cat 上号走同一套预占、挂载和占用记录。挂不上只提示, 不影响已经在跑的游戏。返回挂上的卡, 没挂上返回 null
        /// </summary>
        private async Task<CatMinionLaunch?> AttachMinionAsync(FFXIVProcess launched, DirectoryInfo gamePath, bool dalamudInjected, CancellationToken cancellationToken)
        {
            var process  = launched.UnderlyingProcess;
            var settings = owner.settingsStore.Settings;
            var reserved = false;
            var ok       = false;

            CatMinionLaunch? minion = null;

            try
            {
                // 界面版只起国服游戏
                (minion, var error) = MinionCardSource.Resolve
                (
                    MinionCardSource.Load(),
                    minionSelection,
                    settings.Minion.Id,
                    settings.Minion.Password,
                    MinionCards.VARIANT_CN,
                    MinionAccounts.ConfiguredCnGameRoots()
                );

                if (minion == null)
                {
                    ShowMinionFailure(error ?? "没有可用的 Minion 卡");
                    return null;
                }

                var accountName = (context.IsTemporarySession ? context.LoginResult.OAuthLogin?.InputUserID : owner.accountService.CurrentAccount?.UserName) ?? string.Empty;

                (var reserveError, reserved) = await CatMinionReservations.ReserveAsync(minion, process, accountName, SafeProcessStartedAt).ConfigureAwait(false);

                if (reserveError is { } failure)
                {
                    ShowMinionFailure(failure.Code == CatCodes.ALREADY_ATTACHED ? "这张卡已挂在本机另一个游戏上" : failure.Message);
                    return null;
                }

                var result = await MinionAttacher.AttachAsync(minion, process, gamePath, dalamudInjected, accountName, cancellationToken).ConfigureAwait(false);

                ok = result.Ok;

                if (!ok)
                    ShowMinionFailure(result.Error ?? "MinionLauncher 没有挂上");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Minion] 挂载时发生未处理异常");

                // 不等对话框关掉: 游戏已经起来了, 后面的登记与守护照常进行
                _ = owner.dialogService.ShowExceptionAsync(ex, "Minion", "挂载 Minion 时发生错误, 游戏已经启动, 不受影响");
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
        ///     交接时现取的登录凭证
        /// </summary>
        private CatUiGuardGame NewUiGuardGame(GameLaunchStarted started, CatMinionLaunch? minion)
        {
            var process  = started.Process.UnderlyingProcess;

            // 临时账号不在账号库里, 接管的进程找不到它: 账号名留空, 不写守护记录, 这个游戏不交接
            var userName = context.IsTemporarySession ? string.Empty : owner.accountService.CurrentAccount?.UserName ?? string.Empty;

            return new CatUiGuardGame
            {
                Process = process,
                Record = new GameRecord
                {
                    Pid                       = started.Process.ProcessID,
                    ProcessStartedAt          = SafeProcessStartedAt(process),
                    OperationId               = null,
                    Channel                   = context.AccountType == XIVAccountType.WeGame ? GameRecordChannels.WE_GAME : GameRecordChannels.SDO,
                    AccountName               = userName,
                    AccountUserName           = userName,
                    Dalamud                   = started.DalamudInjected,
                    DalamudRequested          = owner.settingsStore.Settings.Dalamud.Enabled,
                    RestartNoDalamud          = started.ForceNoDalamud,
                    RestartNoThirdPlugins     = started.NoThirdPlugins,
                    RestartNoPlugins          = started.NoPlugins,
                    SndaId                    = context.LoginResult.OAuthLogin?.SndaID,
                    MinionFingerprint         = minion?.Fingerprint,
                    MinionVariant             = minion?.Variant,
                    CrashDialogTimeoutSeconds = CatProtocol.DEFAULT_CRASH_DIALOG_TIMEOUT_SECONDS,
                    GuardPid                  = Environment.ProcessId,
                    GuardStartedAt            = GameRecordWriter.SelfStartedAt,
                    UpdatedAt                 = DateTimeOffset.UtcNow
                },
                Credentials = () => (context.LoginResult.OAuthLogin?.TGT, context.LoginResult.OAuthLogin?.GUID)
            };
        }

        private void ShowMinionFailure(string error)
        {
            Log.Error("[Minion] 挂载失败: {Error}", error);

            // 不等对话框关掉: 游戏已经起来了, 后面的登记与守护照常进行
            _ = owner.dialogService.ShowWarningAsync($"挂载 Minion 失败\n\n{error}\n\n游戏已经启动, 不受影响", "Minion");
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
        private static void StartModuleInjection(FFXIVProcess launched, bool readOnly)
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
        ///     对自家的游戏内模块跑一次自检。模块文件不在就安静跳过, 绝不影响已经在跑的游戏
        /// </summary>
        private static async Task RunMiniModuleGateAsync(FFXIVProcess launched, CancellationToken cancellationToken)
        {
            if (!MiniModuleInjector.ModulePath.Exists)
            {
                Log.Debug("[MiniModule] 没有 {Module}, 跳过", MiniModuleInjector.MODULE_FILE_NAME);
                return;
            }

            try
            {
                await MiniModuleGate.RunAsync(launched.UnderlyingProcess, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[MiniModule] 自检时发生未处理异常（游戏不受影响）");
            }
        }
    }
}
