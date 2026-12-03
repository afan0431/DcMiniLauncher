using XIVLauncher.Game;
using XIVLauncher.Login.Models;

namespace XIVLauncher.Application.GameLaunch;

/// <summary>
///     启动游戏流程上的扩展点: 游戏起来之后挂外部程序、登记守护, 游戏退出后收尾
/// </summary>
public interface IGameLaunchExtension
{
    /// <summary>
    ///     一次启动开始; 必须在启动流程的第一个等待之前调用
    /// </summary>
    /// <param name="context">本次启动的登录结果与大区</param>
    IGameLaunchSession Begin(GameLaunchContext context);
}

/// <summary>
///     一次启动（一个游戏进程）的扩展会话; 流程结束时释放
/// </summary>
public interface IGameLaunchSession : IDisposable
{
    /// <summary>
    ///     游戏进程已经起来
    /// </summary>
    /// <param name="started">游戏进程与本次启动的方式</param>
    /// <param name="cancellationToken">取消登录</param>
    Task OnGameStartedAsync(GameLaunchStarted started, CancellationToken cancellationToken);

    /// <summary>
    ///     崩溃处理器要求重开游戏。返回值在新游戏的启动流程开始后释放
    /// </summary>
    /// <param name="exited">已退出的那个游戏</param>
    /// <param name="canRestart">本进程是否还该重开（游戏已交给别的进程时为 false）</param>
    IDisposable BeginRestart(FFXIVProcess exited, out bool canRestart);

    /// <summary>
    ///     游戏已退出或等待被取消, 放开对它的守护
    /// </summary>
    /// <param name="game">游戏进程</param>
    /// <returns>游戏是否仍归本进程（已交给别的进程时为 false, 本进程不得再收尾）</returns>
    bool Release(FFXIVProcess game);

    /// <summary>
    ///     游戏退出后的收尾
    /// </summary>
    /// <param name="game">游戏进程</param>
    /// <param name="owned"><see cref="Release" /> 的返回值</param>
    Task OnGameExitedAsync(FFXIVProcess game, bool owned);
}

/// <summary>
///     已起来的游戏与本次启动的方式
/// </summary>
/// <param name="Process">游戏进程</param>
/// <param name="GamePath">游戏目录</param>
/// <param name="DalamudInjected">本次是否真的注入了 Dalamud</param>
/// <param name="ForceNoDalamud">本次是否被要求不带 Dalamud</param>
/// <param name="NoThirdPlugins">本次是否不加载第三方插件</param>
/// <param name="NoPlugins">本次是否不加载任何插件</param>
public sealed record GameLaunchStarted
(
    FFXIVProcess  Process,
    DirectoryInfo GamePath,
    bool          DalamudInjected,
    bool          ForceNoDalamud,
    bool          NoThirdPlugins,
    bool          NoPlugins
);
