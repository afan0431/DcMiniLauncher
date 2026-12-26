using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XIVLauncher.CatHost;

namespace XIVLauncher.Test.CatHost;

/// <summary>
///     测试用的 dml-cat/1 客户端: 连管道、发请求、收事件
/// </summary>
internal sealed class CatTestClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream                               pipe;
    private readonly StreamReader                                        reader;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode>> pending = new();
    private readonly SemaphoreSlim                                       writeLock = new(1, 1);
    private readonly Task                                                readLoop;
    private          int                                                 nextId;

    private CatTestClient(NamedPipeClientStream pipe)
    {
        this.pipe = pipe;
        reader    = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
        readLoop  = Task.Run(ReadLoopAsync);
    }

    /// <summary>收到的事件（方法名, 参数）</summary>
    public BlockingCollection<(string Method, JsonNode? Params)> Events { get; } = new();

    /// <summary>对方关闭连接时完成</summary>
    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>底层管道</summary>
    public NamedPipeClientStream Pipe => pipe;

    public static async Task<CatTestClient> ConnectAsync(string pipeName, TimeSpan timeout)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(timeout);
        await pipe.ConnectAsync(cts.Token);
        return new CatTestClient(pipe);
    }

    public async Task<JsonNode> RequestAsync(string method, object? parameters, TimeSpan? timeout = null)
    {
        var id  = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;

        var frame = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });
        await WriteLineAsync(frame);

        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        await using (cts.Token.Register(() => tcs.TrySetCanceled()))
            return await tcs.Task;
    }

    public async Task WriteLineAsync(string line)
    {
        await writeLock.WaitAsync();

        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            await pipe.WriteAsync(bytes);
            await pipe.FlushAsync();
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     等下一个指定方法名的事件, 之前的其它事件一并返回在 seen 里
    /// </summary>
    public (string Method, JsonNode? Params) WaitForEvent(string method, TimeSpan timeout, List<(string Method, JsonNode? Params)>? seen = null)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;

            if (remaining <= TimeSpan.Zero || !Events.TryTake(out var item, remaining))
                throw new TimeoutException($"没有等到事件 {method}");

            seen?.Add(item);

            if (item.Method == method)
                return item;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await pipe.DisposeAsync();

        try
        {
            await readLoop.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // ignored
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync();

                if (line == null)
                    break;

                var node = JsonNode.Parse(line)!;

                if (node["id"] is { } idNode && idNode.GetValueKind() == JsonValueKind.Number && node["method"] == null)
                {
                    if (pending.TryRemove(idNode.GetValue<int>(), out var tcs))
                        tcs.TrySetResult(node);
                }
                else if (node["method"] is { } methodNode)
                    Events.Add((methodNode.GetValue<string>(), node["params"]));
            }
        }
        catch
        {
            // 连接断开
        }
        finally
        {
            Closed.TrySetResult();
        }
    }
}

/// <summary>
///     记录所有报告的假启动器
/// </summary>
internal sealed class FakeGameRunner : ICatGameRunner
{
    public TaskCompletionSource<int> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CatLaunchRequest? Request { get; private set; }

    public ICatLaunchReporter? Reporter { get; private set; }

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<int> RunAsync(CatLaunchRequest request, ICatLaunchReporter reporter, CancellationToken cancellationToken)
    {
        Request  = request;
        Reporter = reporter;
        Started.TrySetResult();
        return Finish.Task;
    }

    public TimeSpan? CloseTimeout { get; private set; }

    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task InjectAsync(bool dalamud, bool minion, bool force, ICatLaunchReporter reporter, CancellationToken cancellationToken)
    {
        if (dalamud)
            reporter.Agent(CatAgentKinds.DALAMUD, true);
        if (minion)
            reporter.Agent(CatAgentKinds.MINION, true, force ? null : CatCodes.ALREADY_ATTACHED);
        return Task.CompletedTask;
    }

    public Task CloseAsync(TimeSpan gracefulTimeout)
    {
        CloseTimeout = gracefulTimeout;
        Closed.TrySetResult();
        return Task.CompletedTask;
    }

    /// <summary>收到的 weGame.confirmSms 的编号</summary>
    public List<string> ConfirmedSms { get; } = [];

    public CatAcceptResult ConfirmWeGameSms(string challengeId)
    {
        ConfirmedSms.Add(challengeId);
        return challengeId == "s-1" ? CatAcceptResult.Ok() : CatAcceptResult.Rejected(CatCodes.NOT_RUNNING, "这条短信验证已经不在了");
    }

    /// <summary>收到的 weGame.answerImageSelect（编号, 格子, 换一组）</summary>
    public List<(string ChallengeId, int[]? Tiles, bool Refresh)> ImageAnswers { get; } = [];

    public CatAcceptResult AnswerWeGameImageSelect(string challengeId, IReadOnlyList<int>? tiles, bool refresh)
    {
        ImageAnswers.Add((challengeId, tiles?.ToArray(), refresh));
        return challengeId == "i-1" ? CatAcceptResult.Ok() : CatAcceptResult.Rejected(CatCodes.NOT_RUNNING, "这道图片验证已经不在了");
    }

    /// <summary>收到的 selectCharacter 的 contentId</summary>
    public List<string> SelectedCharacters { get; } = [];

    public CatAcceptResult SelectCharacter(string contentId)
    {
        SelectedCharacters.Add(contentId);
        return CatAcceptResult.Ok();
    }
}

/// <summary>
///     按顺序记录报告内容的 reporter
/// </summary>
internal sealed class RecordingReporter : ICatLaunchReporter
{
    public ConcurrentQueue<string> Entries { get; } = new();

    public int? Pid { get; private set; }

    /// <summary>任务单通道; 默认没有（启动器不开本机接口）</summary>
    public CatJobChannel? Jobs { get; init; }

    public TaskCompletionSource Running { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Stage(string stage)
    {
        Entries.Enqueue($"stage:{stage}");

        if (stage == CatStages.RUNNING)
            Running.TrySetResult();
    }

    public void Started(int pid, DateTimeOffset processStartedAt)
    {
        Pid = pid;
        Entries.Enqueue("started");
    }

    public void Restarted(int oldPid, int pid, DateTimeOffset processStartedAt)
    {
        Pid = pid;
        Entries.Enqueue("restarted");
        Restart.TrySetResult();
    }

    public TaskCompletionSource Restart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Crashed(int pid) =>
        Entries.Enqueue("crashed");

    public void Agent(string kind, bool ok, string? code = null, string? message = null)
    {
        Entries.Enqueue($"agent:{kind}:{(ok ? "ok" : code)}");

        if (message != null)
            Messages.Enqueue(message);
    }

    public void Exited(int pid, int? exitCode, string? reason = null, string? code = null, string? message = null)
    {
        Entries.Enqueue(reason == null ? "exited" : $"exited:{reason}");

        if (message != null)
            Messages.Enqueue(message);
    }

    public void Failed(string code, string message)
    {
        Entries.Enqueue($"failed:{code}");
        Messages.Enqueue(message);
    }

    public void Authorized(string weGameAccountId, bool captured) =>
        Entries.Enqueue($"authorized:{weGameAccountId}:{(captured ? "captured" : "saved")}");

    /// <summary>所有带文字的报告（日志、失败、代理、退出）里的文字, 查敏感值有没有漏出来用</summary>
    public ConcurrentQueue<string> Messages { get; } = new();

    public void Log(string level, string message) =>
        Messages.Enqueue(message);

    /// <summary>报出来的验证, 按顺序</summary>
    public ConcurrentQueue<CatWeGameChallenge> Challenges { get; } = new();

    public void WeGameChallenge(CatWeGameChallenge challenge)
    {
        Challenges.Enqueue(challenge);
        Entries.Enqueue($"challenge:{challenge.Kind}:{challenge.ChallengeId}");
    }

    public void WeGameChallengeCleared(string challengeId) =>
        Entries.Enqueue($"cleared:{challengeId}");

    public void WeGameScanSwitchFailed(string scan) =>
        Entries.Enqueue($"scanSwitchFailed:{scan}");

    public void WeGameSmsResult(string challengeId, bool passed) =>
        Entries.Enqueue($"smsResult:{challengeId}:{(passed ? "passed" : "notPassed")}");

    /// <summary>硬件自动登录退回手动的原因, 按顺序</summary>
    public ConcurrentQueue<string> HwFallbacks { get; } = new();

    public void WeGameHwLoginFallback(string reason)
    {
        HwFallbacks.Enqueue(reason);
        Entries.Enqueue($"hwFallback:{reason}");
        Messages.Enqueue(reason);
    }

    /// <summary>报出来的角色列表, 按顺序</summary>
    public ConcurrentQueue<(bool NeedsChoice, IReadOnlyList<CatCharacterInfo> Characters)> CharacterLists { get; } = new();

    /// <summary>报出来的已进入游戏的角色, 按顺序</summary>
    public ConcurrentQueue<CatCharacterInfo> EnteredCharacters { get; } = new();

    public void Queueing(int? queuePosition) =>
        Entries.Enqueue($"queue:{queuePosition?.ToString() ?? "?"}");

    public void Characters(bool needsChoice, IReadOnlyList<CatCharacterInfo> characters)
    {
        CharacterLists.Enqueue((needsChoice, characters));
        Entries.Enqueue($"characters:{(needsChoice ? "choose" : "auto")}:{characters.Count}");
    }

    public void Character(CatCharacterInfo character)
    {
        EnteredCharacters.Enqueue(character);
        Entries.Enqueue($"character:{character.Name}@{character.HomeWorld}");
    }

    public void AutoEnterStopped(string code, string message)
    {
        Entries.Enqueue($"stopped:{code}");
        Messages.Enqueue(message);
    }

    /// <summary>报出来的职业等级（pid, 角色, 等级）, 按顺序; 不进 <see cref="Entries" /></summary>
    public ConcurrentQueue<(int Pid, CatLevelsCharacter Character, int[] Levels)> LevelReports { get; } = new();

    public void Levels(int pid, CatLevelsCharacter character, IReadOnlyList<int> levels) =>
        LevelReports.Enqueue((pid, character, levels.ToArray()));

    /// <summary>报出来的副本状态（pid, 是否在副本中, null = 未知）, 按顺序; 不进 <see cref="Entries" /></summary>
    public ConcurrentQueue<(int Pid, bool? InDuty)> DutyReports { get; } = new();

    public void Duty(int pid, bool? inDuty, DateTimeOffset at) =>
        DutyReports.Enqueue((pid, inDuty));

    /// <summary>报出来的计费原文（pid, 原文）, 按顺序; 不进 <see cref="Entries" /></summary>
    public ConcurrentQueue<(int Pid, string Raw)> BillingReports { get; } = new();

    public void Billing(int pid, string raw, DateTimeOffset at) =>
        BillingReports.Enqueue((pid, raw));
}

/// <summary>
///     记录调用、不接硬件的假硬件键盘。遇硬件键盘打不出的字符（非 US-ASCII 可打印）照真实实现返回 false
/// </summary>
internal sealed class StubHidKeyboard : ICatHidKeyboard
{
    public bool OpenResult { get; set; } = true;

    public int TryOpenCount { get; private set; }

    public StringBuilder Typed { get; } = new();

    /// <summary>按过的键, 连按几下就记几条</summary>
    public List<(HidModifiers Modifiers, HidKey Key)> Presses { get; } = [];

    /// <summary>每打一个字之后回调（测试用它在打字途中抢走前台 / 焦点）</summary>
    public Action<char>? OnType { get; set; }

    public string? PortName => OpenResult ? "COM-TEST" : null;

    public bool TryOpen()
    {
        TryOpenCount++;
        return OpenResult;
    }

    public Task<bool> TypeTextAsync(string text, CancellationToken ct)
    {
        if (!CatHid9329Protocol.CanType(text))
            return Task.FromResult(false);

        foreach (var c in text)
        {
            Typed.Append(c);
            OnType?.Invoke(c);
        }

        return Task.FromResult(true);
    }

    public Task PressAsync(HidModifiers modifiers, HidKey key, CancellationToken ct, int count = 1)
    {
        for (var i = 0; i < count; i++)
            Presses.Add((modifiers, key));

        return Task.CompletedTask;
    }
}

/// <summary>
///     假的前台与焦点操作。SignedIn 翻 true 后登录窗消失; ForegroundLostUntil / PasswordFocusLostUntil 控制前几次核对返回 false（模拟被抢走）;
///     GameStarted 翻 true 后算游戏的登录组件已起来
/// </summary>
internal sealed class StubWeGameForeground : ICatWeGameForeground
{
    private int foregroundChecks;
    private int passwordChecks;

    public CatWeGameWindowRect? Login { get; set; } = new(0, 0, 1210, 680);

    public bool SignedIn { get; set; }

    /// <summary>切前台成不成功</summary>
    public bool FocusResult { get; set; } = true;

    /// <summary>前几次 <see cref="LoginWindowIsForeground" /> 返回 false, 之后一直 true</summary>
    public int ForegroundLostUntil { get; set; }

    /// <summary>前几次 <see cref="PasswordBoxFocused" /> 返回 false, 之后一直 true</summary>
    public int PasswordFocusLostUntil { get; set; }

    /// <summary>密码框露没露出来（在不在账号密码页）</summary>
    public bool PasswordVisible { get; set; } = true;

    public bool GameStarted { get; set; }

    public int FocusCount { get; private set; }

    public int PasswordFocusCount { get; private set; }

    public CatWeGameWindowRect? LoginWindow() => SignedIn ? null : Login;

    public bool FocusLoginWindow()
    {
        FocusCount++;
        return LoginWindow() != null && FocusResult;
    }

    public bool LoginWindowIsForeground() => ++foregroundChecks > ForegroundLostUntil;

    public bool PasswordBoxVisible() => !SignedIn && PasswordVisible;

    public bool FocusPasswordBox()
    {
        PasswordFocusCount++;
        return PasswordBoxVisible();
    }

    public bool PasswordBoxFocused() => ++passwordChecks > PasswordFocusLostUntil;

    public bool GameLoginStartedSince(DateTime since) => GameStarted;
}

/// <summary>
///     假的 WeGame 屏幕操作。截窗可以换成探针（测试驱动状态变化）; 主界面状态与选大区对话框可设, 点击都记下来
/// </summary>
internal sealed class StubWeGameScreen : ICatWeGameScreen
{
    public CatWeGameLoginWindow? Window { get; set; } = new(1210, 680);

    /// <summary>设了就由它给出每次截窗的结果, 不看 <see cref="Window" /></summary>
    public Func<CatWeGameLoginWindow?>? CaptureProbe { get; set; }

    /// <summary>主界面; 默认没出来</summary>
    public CatWeGameMainWindow? Main { get; set; }

    /// <summary>设了就由它给出主界面, 不看 <see cref="Main" /></summary>
    public Func<CatWeGameMainWindow?>? MainProbe { get; set; }

    public bool RegionDialogOpen { get; set; }

    public int RegionConfirms { get; private set; }

    public Func<bool> PasswordRejectedProbe { get; set; } = () => false;

    public List<(int X, int Y)> Clicks { get; } = [];

    public List<(int X, int Y)> MainClicks { get; } = [];

    /// <summary>点登录窗口时回调</summary>
    public Action<int, int>? OnClick { get; set; }

    /// <summary>点主界面时回调</summary>
    public Action<int, int>? OnMainClick { get; set; }

    /// <summary>确认选大区时回调</summary>
    public Action? OnRegionConfirm { get; set; }

    public CatWeGameLoginWindow? CaptureLoginWindow() => CaptureProbe != null ? CaptureProbe() : Window;

    public bool ClickLoginWindow(int x, int y)
    {
        Clicks.Add((x, y));
        OnClick?.Invoke(x, y);
        return Window != null;
    }

    public CatWeGameSmsPrompt? FindSmsPrompt() => null;

    public bool ConfirmSmsPrompt() => false;

    public CatWeGameMainWindow? CaptureMainWindow() => MainProbe != null ? MainProbe() : Main;

    public bool ClickMainWindow(int x, int y)
    {
        MainClicks.Add((x, y));
        OnMainClick?.Invoke(x, y);
        return true;
    }

    public bool ConfirmRegionDialog()
    {
        if (!RegionDialogOpen)
            return false;

        RegionConfirms++;
        OnRegionConfirm?.Invoke();
        return true;
    }

    public bool PasswordRejected() => PasswordRejectedProbe();
}

/// <summary>
///     记下每一下点击的假点击器; Result 决定点没点出去, OnClick 在点的时候回调（测试用它换画面）
/// </summary>
internal sealed class RecordingClicker : ICatWeGameClicker
{
    private readonly object sync = new();
    private readonly List<(int X, int Y)> clicks = [];

    public bool Result { get; set; } = true;

    public Action<int, int>? OnClick { get; set; }

    public List<(int X, int Y)> Clicks
    {
        get
        {
            lock (sync)
                return [..clicks];
        }
    }

    public Task<bool> ClickAsync(int x, int y, CancellationToken cancellationToken)
    {
        lock (sync)
            clicks.Add((x, y));

        OnClick?.Invoke(x, y);
        return Task.FromResult(Result);
    }
}

internal static class CatTestNames
{
    public static string NewPipeName() => CatProtocol.PIPE_NAME_PREFIX + Guid.NewGuid().ToString("N");

    public static string NewToken() => Convert.ToHexString(Guid.NewGuid().ToByteArray()) + Convert.ToHexString(Guid.NewGuid().ToByteArray());
}
