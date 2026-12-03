using System.Collections.Concurrent;
using Serilog;
using XIVLauncher.Login.Models;

namespace XIVLauncher.InGame;

/// <summary>一次换登录大区的结果。<see cref="Message" /> 在失败时是给用户看的原因。</summary>
public sealed record InGameLobbyResult(bool Ok, string Message)
{
    public static InGameLobbyResult Succeeded(string areaName) => new(true, $"已换到 {areaName}");

    public static InGameLobbyResult Failed(string message) => new(false, message);
}

/// <summary>
///     不退客户端, 让已经在跑的游戏在标题界面换一个大区的大厅重新登录; 进程内的每一步由注入的游戏内模块执行, 本类只按顺序下命令。
///     另管每个客户端的管道闸: 模块的管道只允许一个连接, 换大区、自动进入角色、读选角列表要串行。
/// </summary>
/// <param name="refreshSessionId">现取一张登录票据</param>
public sealed class InGameLobbyService(Func<Task<string>> refreshSessionId)
{
    /// <summary>returnToTitle 是异步的，等游戏真回到标题界面</summary>
    private static readonly TimeSpan TITLE_TIMEOUT = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     角色在世界里时用哪种方式登出。<c>LOGOUT</c> = 发 <c>/logout</c> 文本命令再确认对话框
    ///     （等同玩家自己操作, 最保守）；<c>LOGOUT DIRECT</c> = 直接调 <c>AgentLobby::HandleLogout</c>
    ///     （更底层, 不弹确认框）。
    /// </summary>
    private const string LOGOUT_COMMAND = "LOGOUT";

    /// <summary>文本命令登出等不到选角界面时降级用的直接登出</summary>
    private const string LOGOUT_DIRECT_COMMAND = "LOGOUT DIRECT";

    private const string LOGOUT_TIMEOUT_MARKER = "logout-timeout";

    /// <summary>按 PID 分开 —— 多开时各客户端互不影响</summary>
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> GATES = new();

    /// <summary>
    ///     占住这个客户端的闸。已被占着时返回 null, 不排队; 用完 Dispose 放开。
    /// </summary>
    public static IDisposable? TryEnterGate(int gameProcessId)
    {
        var gate = GATES.GetOrAdd(gameProcessId, _ => new SemaphoreSlim(1, 1));
        return gate.Wait(0) ? new GateLease(gate) : null;
    }

    /// <summary>这个客户端的闸是否正被占着</summary>
    public static bool IsGateHeld(int gameProcessId) =>
        GATES.TryGetValue(gameProcessId, out var gate) && gate.CurrentCount == 0;

    private sealed class GateLease(SemaphoreSlim gate) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                gate.Release();
        }
    }

    /// <summary>
    ///     换登录大区 —— 只换用哪个大厅登录, 不动任何角色。用调用方已经连好的模块通道（调用方自己占着闸和管道）,
    ///     步骤: 回标题 → 现取票据 → 改主机名 → 作废大厅上下文 → 写票据 → 点「开始游戏」; 发出「开始游戏」后即返回, 不等选角界面。
    ///     角色已经在游戏里时不替他登出, 直接报失败。
    /// </summary>
    public async Task<InGameLobbyResult> SwitchLoginAreaAsync
    (
        IMiniModuleChannel module,
        int                gameProcessId,
        LoginArea          targetArea,
        IProgress<string>? progress,
        CancellationToken  cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(targetArea.AreaLobby) ||
            string.IsNullOrWhiteSpace(targetArea.AreaConfigUpload) ||
            string.IsNullOrWhiteSpace(targetArea.AreaGM))
            return InGameLobbyResult.Failed($"大区 {targetArea.AreaName} 缺少主机名信息");

        try
        {
            var where = await module.SendAsync("WHERE", cancellationToken).ConfigureAwait(false);

            // 片头动画/读盘期间什么都做不了（_TitleMenu 都不存在）。模块会给游戏窗口投 ESC 把动画结束掉,
            // 不需要人工干预。客户端在标题界面闲置久了就会飘进动画, 无人值守时这是常态。
            if (where.Contains("where=busy", StringComparison.Ordinal))
            {
                Report(progress, "客户端在播片头动画, 正在跳过…");
                where = await module.SendAsync("SKIPMOVIE", cancellationToken).ConfigureAwait(false);
            }

            // returnToTitle 属于大厅上下文, 在世界里调用必崩（C0000005, 崩在主线程 tick 里）, 所以角色在游戏里时不往下走
            if (where.Contains("where=ingame", StringComparison.Ordinal))
                return InGameLobbyResult.Failed("角色已经在游戏里, 没有换大区");

            if (!where.Contains("where=title", StringComparison.Ordinal))
            {
                // 在角色选择界面 —— 退回标题, 换大区那几步要在标题界面做
                Report(progress, "正在返回标题界面…");
                await CommandAsync(module, "RETURNTITLE", cancellationToken).ConfigureAwait(false);
            }

            if (!await WaitForTitleAsync(module, progress, cancellationToken).ConfigureAwait(false))
                return InGameLobbyResult.Failed("等不到标题界面");

            // 挂在标题界面会被踢, 全程保活
            await CommandAsync(module, "KEEPALIVE ON", cancellationToken).ConfigureAwait(false);

            try
            {
                // 现取一张新票据 —— 旧的和原大区绑定, 换大区后必然失效
                Report(progress, "正在换取新的登录票据…");
                var sid = await refreshSessionId().ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(sid))
                    return InGameLobbyResult.Failed("没能取到新的登录票据");

                // 改主机名 → 作废大厅上下文 → 写新票据
                // ⚠ 顺序不能动: 不做 RELEASE 的话 title→login 会复用缓存的大厅会话, 改过的主机名根本不会被重读
                Report(progress, "正在切换大区…");
                await CommandAsync(module, $"SETHOSTS {targetArea.AreaLobby} {targetArea.AreaConfigUpload} {targetArea.AreaGM}", cancellationToken).ConfigureAwait(false);
                await CommandAsync(module, "RELEASE", cancellationToken).ConfigureAwait(false);
                await CommandAsync(module, $"SETSID {sid}", cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await TryCommandAsync(module, "KEEPALIVE OFF", cancellationToken).ConfigureAwait(false);
            }

            // 点「开始游戏」
            Report(progress, "正在重新登录…");
            await CommandAsync(module, "LOGIN", cancellationToken).ConfigureAwait(false);

            Log.Information("[InGameLobby] 完成: {Area} (PID={Pid} 全程未变)", targetArea.AreaName, gameProcessId);
            return InGameLobbyResult.Succeeded(targetArea.AreaName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[InGameLobby] 换登录大区失败");
            return InGameLobbyResult.Failed(ex.Message);
        }
    }

    private static async Task<bool> WaitForTitleAsync(IMiniModuleChannel module, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TITLE_TIMEOUT;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var response = await module.SendAsync("TITLEREADY", cancellationToken).ConfigureAwait(false);

            if (response.Contains("ready=1", StringComparison.Ordinal))
                return true;

            // 等的过程中也可能飘进片头动画（返回标题后闲置)，顺手让模块把它跳掉
            await module.SendAsync("SKIPMOVIE", cancellationToken).ConfigureAwait(false);

            Report(progress, "等待回到标题界面…");
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    ///     把在世界里的角色登出到选角界面。文本命令登出超时（弹窗、过场挡住确认框）时,
    ///     先确认角色是否仍在世界里, 仍在则改发一次 <c>LOGOUT DIRECT</c>, 再不成才抛。
    /// </summary>
    internal static async Task LogoutFromWorldAsync(IMiniModuleChannel module, CancellationToken cancellationToken)
    {
        var response = await module.SendAsync(LOGOUT_COMMAND, cancellationToken).ConfigureAwait(false);

        if (response.StartsWith("OK", StringComparison.Ordinal))
            return;

        if (!response.Contains(LOGOUT_TIMEOUT_MARKER, StringComparison.Ordinal))
            throw new InvalidOperationException($"模块命令 {LOGOUT_COMMAND} 失败: {response}");

        var where = await module.SendAsync("WHERE", cancellationToken).ConfigureAwait(false);

        if (!where.Contains("where=ingame", StringComparison.Ordinal))
            return;

        Log.Warning("[InGameLobby] 登出超时, 改用直接登出重试: {Response}", response);

        var direct = await module.SendAsync(LOGOUT_DIRECT_COMMAND, cancellationToken).ConfigureAwait(false);

        if (!direct.StartsWith("OK", StringComparison.Ordinal))
            throw new InvalidOperationException($"模块命令 LOGOUT 失败: {response}; 直接登出也失败: {direct}");
    }

    /// <summary>发一条模块命令, 回应不是 OK 就抛 —— 换大区这几步任何一步没成都不能继续往下走。</summary>
    private static async Task CommandAsync(IMiniModuleChannel module, string command, CancellationToken cancellationToken)
    {
        var response = await module.SendAsync(command, cancellationToken).ConfigureAwait(false);

        if (!response.StartsWith("OK", StringComparison.Ordinal))
        {
            // ⚠ SETSID 带着登录票据, 报错里只能出现命令名
            var safeName = command.Split(' ')[0];
            throw new InvalidOperationException($"模块命令 {safeName} 失败: {response}");
        }
    }

    private static async Task TryCommandAsync(IMiniModuleChannel module, string command, CancellationToken cancellationToken)
    {
        try
        {
            await module.SendAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[InGameLobby] 收尾命令 {Command} 失败, 忽略", command);
        }
    }

    private static void Report(IProgress<string>? progress, string message)
    {
        Log.Information("[InGameLobby] {Message}", message);
        progress?.Report(message);
    }
}
