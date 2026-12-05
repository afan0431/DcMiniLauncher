using System.Collections.Concurrent;
using Serilog;

namespace XIVLauncher.InGame;

/// <summary>
///     游戏内模块的辅助操作: 每个客户端的管道闸（模块的管道只允许一个连接, 自动进入角色、读选角列表等要串行）, 以及把角色登出到选角界面。
/// </summary>
public static class InGameLobbyService
{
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
}
