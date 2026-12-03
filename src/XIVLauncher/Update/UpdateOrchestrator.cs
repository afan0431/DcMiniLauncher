using System.Diagnostics;
using System.IO;
using Serilog;
using Velopack;
using Velopack.Sources;
using XIVLauncher.Application.Update;
using XIVLauncher.CatHost;
using XIVLauncher.Core.Constants;

namespace XIVLauncher.Update;

/// <summary>
///     启动器自更新里本仓库自己的部分: 判断现在更新会不会结束正守着游戏的启动器, 以及给 Cat 工作台用的无界面更新
/// </summary>
internal static class UpdateOrchestrator
{
    /// <summary>有游戏在由 Cat 运行时给用户看的提示</summary>
    internal const string CAT_RUNNING_MESSAGE = "有游戏正在由 Cat 运行, 本次先不更新启动器, 稍后再更新";

    /// <summary>
    ///     有游戏在由 Cat（无界面启动）运行时不应用更新: Velopack 应用更新会结束安装目录下的所有进程, 包括守护游戏的无界面进程
    /// </summary>
    internal static Func<bool> IsCatHostRunning { get; set; } = CatHostPresence.IsAnyRunning;

    /// <summary>界面版启动器正守着游戏时给用户看的提示</summary>
    internal const string GAME_GUARDED_MESSAGE = "有启动器正守着运行中的游戏, 本次先不更新启动器, 稍后再更新";

    /// <summary>
    ///     有界面版启动器正守着游戏时同样不应用更新: 守护进程被结束后, 崩溃就没人重启
    /// </summary>
    internal static Func<bool> IsGameGuarded { get; set; } = GameGuardPresence.IsAnyRunning;

    /// <summary>
    ///     现在应用更新会不会结束正守着游戏的启动器进程（无界面的或界面版的）
    /// </summary>
    internal static bool WouldKillGameGuard() => IsCatHostRunning() || IsGameGuarded();

    /// <summary>
    ///     现在不能更新启动器时给用户看的原因; 可以更新时为 null
    /// </summary>
    internal static string? BlockedReason() =>
        IsCatHostRunning() ? CAT_RUNNING_MESSAGE :
        IsGameGuarded()    ? GAME_GUARDED_MESSAGE :
                             null;

    /// <summary>无界面更新的结果: 有新版本, 但有启动器正守着游戏, 没装</summary>
    internal const string SILENT_GUARDED = "guarded";

    /// <summary>无界面更新的结果: 有新版本, 但安装目录下还有别的启动器开着, 没装</summary>
    internal const string SILENT_IN_USE = "inUse";

    /// <summary>无界面更新的结果: 本进程不在 Velopack 安装目录里, 无从更新</summary>
    internal const string SILENT_NOT_INSTALLED = "notInstalled";

    /// <summary>无界面更新的结果: 已是最新</summary>
    internal const string SILENT_UP_TO_DATE = "upToDate";

    /// <summary>无界面更新的结果: 新版本已下载, 本进程退出后安装</summary>
    internal const string SILENT_APPLYING = "applying";

    /// <summary>
    ///     安装目录下除本进程外是否还有启动器在运行。测试时可替换
    /// </summary>
    internal static Func<bool> IsInstallInUse { get; set; } = IsInstallInUseByOthers;

    /// <summary>
    ///     无界面更新用的更新器（检查、下载、退出后安装）。测试时可替换
    /// </summary>
    internal static Func<ISilentUpdater> CreateSilentUpdater { get; set; } = () => new VelopackSilentUpdater();

    /// <summary>
    ///     无界面更新的更新器: 认安装目录、查新版本、下载、本进程退出后安装
    /// </summary>
    internal interface ISilentUpdater
    {
        /// <summary>本进程是否在 Velopack 安装目录里</summary>
        bool IsInstalled { get; }

        /// <summary>查有没有新版本, 有则返回版本号, 没有返回 null</summary>
        Task<string?> CheckAsync();

        /// <summary>下载上一次查到的新版本</summary>
        Task DownloadAsync();

        /// <summary>本进程退出后安装已下载的新版本, 装完不重启启动器</summary>
        void ApplyAfterExit();
    }

    /// <summary>
    ///     按发行源走 Velopack 的更新器
    /// </summary>
    private sealed class VelopackSilentUpdater : ISilentUpdater
    {
        private readonly UpdateManager updateManager = new
        (
            new SimpleWebSource(Links.LAUNCHER_DISTRIBUTE_BASE_URL, new XLHttpClientFileDownloader()),
            new UpdateOptions
            {
                ExplicitChannel       = "win",
                AllowVersionDowngrade = false
            }
        );

        private UpdateInfo? newRelease;

        public bool IsInstalled => updateManager.IsInstalled;

        public async Task<string?> CheckAsync()
        {
            newRelease = await updateManager.CheckForUpdatesAsync().ConfigureAwait(false);
            return newRelease?.TargetFullRelease.Version.ToString();
        }

        public Task DownloadAsync() =>
            updateManager.DownloadUpdatesAsync(newRelease ?? throw new InvalidOperationException("还没有查到新版本"));

        public void ApplyAfterExit() =>
            updateManager.WaitExitThenApplyUpdates(newRelease ?? throw new InvalidOperationException("还没有查到新版本"), true, false);
    }

    /// <summary>
    ///     不显示任何窗口地检查、下载并安装启动器更新, 装完不重启启动器。先查有没有新版本, 没有就不看别的;
    ///     有新版本时, 安装会结束安装目录下的所有启动器进程, 所以有启动器正守着游戏、或安装目录下还有别的启动器开着时都不装
    ///     （下载后才发现的, 已下载的留到下次）; 从安装目录之外的副本运行的无界面进程不受影响。返回结果代码。
    /// </summary>
    internal static async Task<string> RunSilentAsync()
    {
        var updater = CreateSilentUpdater();

        if (!updater.IsInstalled)
            return SILENT_NOT_INSTALLED;

        if (await updater.CheckAsync().ConfigureAwait(false) is not { } version)
            return SILENT_UP_TO_DATE;

        if (WouldKillGameGuard())
        {
            Log.Information("[CatUpdate] 发现新版本 {Version}, 有启动器正守着游戏, 本次不装", version);
            return SILENT_GUARDED;
        }

        if (IsInstallInUse())
        {
            Log.Information("[CatUpdate] 发现新版本 {Version}, 安装目录下还有别的启动器开着, 本次不装", version);
            return SILENT_IN_USE;
        }

        Log.Information("[CatUpdate] 发现新版本 {Version}, 开始下载", version);
        await updater.DownloadAsync().ConfigureAwait(false);

        // 下载期间可能有游戏刚起来、或有人打开了启动器
        if (WouldKillGameGuard())
            return SILENT_GUARDED;

        if (IsInstallInUse())
            return SILENT_IN_USE;

        updater.ApplyAfterExit();
        return SILENT_APPLYING;
    }

    /// <summary>
    ///     安装目录（本进程所在目录的上一级）下是否有除本进程外的启动器进程; 读不到某个进程的路径时按有算
    /// </summary>
    private static bool IsInstallInUseByOthers()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "XIVLauncherCN.exe");

        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId)
                    continue;

                try
                {
                    if (process.MainModule?.FileName is not { } image || image.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "[CatUpdate] 读不到启动器进程 {Pid} 的路径, 按安装目录在用处理", process.Id);
                    return true;
                }
            }
        }

        return false;
    }
}
