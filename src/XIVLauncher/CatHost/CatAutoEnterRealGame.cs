using System.Diagnostics;
using Serilog;
using XIVLauncher.InGame;
using XIVLauncher.Login.Models;

namespace XIVLauncher.CatHost;

/// <summary>
///     自动进入角色的真实游戏一侧: 注入并连上游戏内模块, 换大厅用 <see cref="InGameLobbyService" /> 的那套步骤。
///     管道和闸（按进程号）只在发命令时占着, <see cref="Release" /> 后别的操作才用得了模块。
///     不自动进入角色的游戏读职业等级（<see cref="CatLevelWatch" />）也用它注入和通话。
/// </summary>
internal sealed class CatAutoEnterRealGame : ICatAutoEnterGame, IDisposable
{
    private const int PIPE_CONNECT_TIMEOUT_MS = 10_000;

    private readonly Process                   process;
    private readonly Func<Task<string>>        refreshSessionId;
    private readonly IReadOnlyList<LoginArea>  areas;
    private readonly Action<string>            areaEntered;
    private readonly Stopwatch                 clock = Stopwatch.StartNew();

    private MiniModuleClient? module;
    private IDisposable?      gate;

    /// <summary>
    ///     创建
    /// </summary>
    /// <param name="process">游戏进程</param>
    /// <param name="refreshSessionId">现取一张登录票据（换大厅用）</param>
    /// <param name="areas">大区列表（含各大区的主机名）</param>
    /// <param name="currentAreaName">游戏启动时连的大区</param>
    /// <param name="areaEntered">角色在某个大区进入游戏后调用</param>
    public CatAutoEnterRealGame(Process process, Func<Task<string>> refreshSessionId, IReadOnlyList<LoginArea> areas, string currentAreaName, Action<string> areaEntered)
    {
        this.process          = process;
        this.refreshSessionId = refreshSessionId;
        this.areas            = areas;
        this.areaEntered      = areaEntered;
        CurrentAreaName       = currentAreaName;
    }

    /// <inheritdoc />
    public string CurrentAreaName { get; private set; }

    /// <inheritdoc />
    public int ProcessId => process.Id;

    /// <summary>
    ///     接管来的游戏（原守护进程起的）: 里面没有模块时, 补注入受环境变量 <see cref="CatModuleInjection.ADOPT_INJECT_VARIABLE" /> 控制,
    ///     并且多个游戏同时被接管（更新启动器后）时经跨进程锁一个一个注、注完隔一会儿再放下一个
    /// </summary>
    public bool AdoptedGame { get; init; }

    /// <summary>
    ///     只为读当前角色和职业等级而注入（不自动进入角色的游戏）: 模块按只读模式装, 不装标题守卫, 游戏的行为与没注入时一样。
    ///     模块已经在了（带 Minion 的上号已按完整模式注过）就照旧
    /// </summary>
    public bool ReadOnlyModule { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<string> AreaNames => areas.Select(x => x.AreaName).ToArray();

    /// <inheritdoc />
    public TimeSpan Elapsed => clock.Elapsed;

    /// <inheritdoc />
    public bool ModuleBusy =>
        gate == null && InGameLobbyService.IsGateHeld(process.Id);

    /// <inheritdoc />
    public bool HasExited
    {
        get
        {
            try
            {
                return process.HasExited;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    /// <inheritdoc />
    public Task<string?> AttachAsync(CancellationToken cancellationToken) =>
        CatModuleInjection.InjectWhenReadyAsync(new CatProcessModuleTarget(process), ReadOnlyModule, AdoptedGame, null, cancellationToken);

    /// <inheritdoc />
    public async Task<string> SendAsync(string command, CancellationToken cancellationToken)
    {
        if (module == null)
        {
            gate ??= InGameLobbyService.TryEnterGate(process.Id) ?? throw new InvalidOperationException("游戏内模块正被别的操作占用");

            var client = new MiniModuleClient(process.Id);

            try
            {
                await client.ConnectAsync(PIPE_CONNECT_TIMEOUT_MS, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                Release();
                throw;
            }

            module = client;
        }

        try
        {
            return await module.SendAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release();
            throw;
        }
    }

    /// <inheritdoc />
    public void Release()
    {
        module?.Dispose();
        module = null;
        gate?.Dispose();
        gate = null;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<CatAutoEnterWorld>> LoadWorldsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(CatWorlds.All);

    /// <inheritdoc />
    public async Task<string?> SwitchAreaAsync(string areaName, CancellationToken cancellationToken)
    {
        var area = areas.FirstOrDefault(x => string.Equals(x.AreaName, areaName, StringComparison.Ordinal));

        if (area == null)
            return $"大区列表里没有 {areaName}";

        // 换大厅的步骤全程走本对象的通道: 闸和管道由这里占着
        var result = await new InGameLobbyService(refreshSessionId)
                           .SwitchLoginAreaAsync(this, process.Id, area, null, cancellationToken)
                           .ConfigureAwait(false);

        if (!result.Ok)
            return result.Message;

        CurrentAreaName = area.AreaName;
        return null;
    }

    /// <inheritdoc />
    public void AreaEntered(string areaName)
    {
        try
        {
            areaEntered(areaName);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[CatAutoEnter] 记录角色所在大区失败");
        }
    }

    /// <inheritdoc />
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay, cancellationToken);

    /// <inheritdoc />
    public void Dispose() => Release();
}
