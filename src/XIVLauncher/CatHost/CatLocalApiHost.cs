using Serilog;
using XIVLauncher.Core.Utilities;
using XIVLauncher.InGame;

namespace XIVLauncher.CatHost;

/// <summary>
///     开关本机接口 <c>/cat/…</c> 的监听（127.0.0.1）。游戏内 Afan 按游戏进程号读端口文件找到这里, 取任务单、报进度、交角色快照
/// </summary>
/// <param name="endpoints">处理方; null 时不开监听</param>
internal sealed class CatLocalApiHost(ICatLocalEndpoints? endpoints) : IDisposable
{
    /// <summary>不指定端口时, 随机取的端口没绑上最多再换几次</summary>
    private const int RANDOM_PORT_ATTEMPTS = 3;

    /// <summary>等监听真正开始的上限</summary>
    private static readonly TimeSpan ListenTimeout = TimeSpan.FromSeconds(5);

    private CatLocalListener? listener;

    /// <summary>当前监听端口; 0 = 没在监听</summary>
    public int Port { get; private set; }

    /// <summary>
    ///     开监听, 返回端口号; 没开成返回 0
    /// </summary>
    /// <param name="port">
    ///     要绑的端口: 接管在跑的游戏时必须是原守护进程用的那个（游戏内已经记下了）, 绑不上返回 0;
    ///     不给时随机取, 绑不上换一个再试
    /// </param>
    public async Task<int> StartAsync(int? port = null)
    {
        Stop();

        if (endpoints == null)
            return 0;

        // 上一轮被强杀时留下的端口文件会让游戏内那侧一直往死端口上撞, 先扫掉
        RunningGameRegistry.PruneStalePortFiles();

        for (var attempt = 1; attempt <= (port == null ? RANDOM_PORT_ATTEMPTS : 1); attempt++)
        {
            var candidate = port ?? APIHelper.GetAvailablePort();
            var created   = new CatLocalListener(candidate, endpoints);

            if (await created.StartAsync(ListenTimeout).ConfigureAwait(false))
            {
                listener = created;
                Port     = candidate;
                break;
            }

            Log.Error("[CatLocal] 端口 {Port} 没绑上（第 {Attempt} 次）", candidate, attempt);
            created.Dispose();
        }

        RunningGameRegistry.CurrentLocalApiPort = Port;

        if (Port == 0)
            Log.Error("[CatLocal] 本机接口端口没能打开, 游戏内取不到任务单");
        else
            Log.Information("[CatLocal] 本机接口端口: {Port}", Port);

        return Port;
    }

    /// <summary>关掉监听</summary>
    public void Stop()
    {
        var current = listener;
        listener = null;
        Port     = 0;

        RunningGameRegistry.CurrentLocalApiPort = 0;

        try
        {
            current?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[CatLocal] 无法关闭本机接口监听");
        }
    }

    /// <inheritdoc />
    public void Dispose() =>
        Stop();
}
