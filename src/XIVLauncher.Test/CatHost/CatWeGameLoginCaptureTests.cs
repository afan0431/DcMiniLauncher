using System.IO;
using System.Net.Http;
using XIVLauncher.Accounts;
using XIVLauncher.Accounts.Cred;
using XIVLauncher.CatHost;
using XIVLauncher.Core;
using XIVLauncher.Game;
using XIVLauncher.Login.Exceptions;
using XIVLauncher.Login.WeGame;
using XIVLauncher.Test.International;
using Xunit;

namespace XIVLauncher.Test.CatHost;

/// <summary>
///     WeGame 号就地登录: 全部用假的本机环境和假的账号库, 不拉起 WeGame、不结束进程、不碰真实账号库
/// </summary>
[Collection(SerilogCaptureCollection.NAME)]
public sealed class CatWeGameLoginCaptureTests
{
    private const string REQUESTED = "123456";
    private const string USER_ID   = "10000000000000001";
    private const string TOKEN     = "captured-token-AAAA";
    private const string HANDED    = "handed-off-token-DDDD";

    private const string UI_HINT = "请在这台电脑的 DcMiniLauncher 界面版里用 WeGame 方式重新登录一次";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly FakeEnvironment   environment = new();
    private readonly FakeStore         store       = new();
    private readonly RecordingReporter reporter    = new();
    private readonly CatLogRedactor    redactor    = new();
    private readonly List<string>      loginTokens = [];

    /// <summary>工作台外壳靠程序集里有没有这个类型名判断启动器是否支持就地登录, 名字和命名空间不能改</summary>
    [Fact]
    public void TypeNameIsStable()
    {
        Assert.Equal("XIVLauncher.CatHost.CatWeGameLoginCapture", typeof(CatWeGameLoginCapture).FullName);
        Assert.Same(typeof(CatInternationalGameRunner).Assembly, typeof(CatWeGameLoginCapture).Assembly);
        Assert.Equal("waitingWeGameLogin", CatStages.WAITING_WE_GAME_LOGIN);
    }

    /// <summary>工作台外壳靠程序集里有没有这个类型名判断能不能下发 WeGame 登录信息, 名字和命名空间不能改</summary>
    [Fact]
    public void TokenHandoff_TypeNameIsStable()
    {
        Assert.Equal("XIVLauncher.CatHost.CatWeGameTokenHandoff", typeof(CatWeGameTokenHandoff).FullName);
        Assert.Same(typeof(CatWeGameLoginCapture).Assembly, typeof(CatWeGameTokenHandoff).Assembly);
    }

    [Fact]
    public void AuthOnly_TypeNameIsStable()
    {
        Assert.Equal("XIVLauncher.CatHost.CatWeGameAuthOnly", typeof(CatWeGameAuthOnly).FullName);
        Assert.Same(typeof(CatWeGameLoginCapture).Assembly, typeof(CatWeGameAuthOnly).Assembly);
        Assert.Equal("launch.authorized", CatWeGameAuthOnly.EVENT);
        Assert.Equal("authorized", CatStages.AUTHORIZED);
    }

    [Fact]
    public void ClientProcessNames_NeverIncludeTheGameOrTheService()
    {
        Assert.Equal(["wegame", "wegame_env", "tgp_daemon"], CatWeGameLoginRealEnvironment.ClientProcessNames);
        Assert.DoesNotContain(CatWeGameLoginRealEnvironment.ClientProcessNames, x => x.Contains("ffxiv", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("wegameservice", CatWeGameLoginRealEnvironment.ClientProcessNames);
        Assert.DoesNotContain("rail", CatWeGameLoginRealEnvironment.ClientProcessNames);
    }

    #region 三种情况都进入等待登录

    [Fact]
    public async Task NoRow_WaitsForLogin_ThenCreatesRowWithRequestedNumberAsNote()
    {
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var capture = Create();

        var row    = await capture.FindRowAsync(Request(true), reporter, CancellationToken.None);
        var result = await capture.LoginAsync(Request(true), row, reporter, LoginOk, CancellationToken.None);

        Assert.Equal(new CatWeGameRow(USER_ID, REQUESTED), row);
        Assert.Equal((USER_ID, TOKEN, (string?)REQUESTED), Assert.Single(store.Saved));
        Assert.Equal("ok:" + TOKEN, result);
        Assert.Equal([TOKEN], loginTokens);

        // 先确认没人在等、结束 WeGame 客户端, 拉起后才报等待; 取到后回到准备; 只等这一次
        Assert.Equal(["stop", "launch"], environment.Calls);
        Assert.Equal(["stage:waitingWeGameLogin", "stage:preparing"], reporter.Entries);
        Assert.Equal(0, store.ReadTokenCount);
        Assert.True(capture.Captured);
    }

    [Fact]
    public async Task RowWithoutToken_WaitsForLogin_ThenUpdatesTheSameRow()
    {
        store.Add(USER_ID, "老王 QQ123456", null);
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var capture = Create();

        var row    = await capture.FindRowAsync(Request(true), reporter, CancellationToken.None);
        var result = await capture.LoginAsync(Request(true), row, reporter, LoginOk, CancellationToken.None);

        Assert.Equal("ok:" + TOKEN, result);
        Assert.Equal(["stage:waitingWeGameLogin", "stage:preparing"], reporter.Entries);

        // 已经对得上的行不动备注
        Assert.Equal((USER_ID, TOKEN, (string?)null), Assert.Single(store.Saved));
        Assert.Equal("老王 QQ123456", store.Rows.Single().Note);
    }

    [Fact]
    public async Task RejectedToken_IsCleared_ThenWaitsForLogin_AndLogsInWithTheNewOne()
    {
        store.Add(USER_ID, REQUESTED, "old-token-BBBB");
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var capture = Create();

        var row = await capture.FindRowAsync(Request(true), reporter, CancellationToken.None);
        var result = await capture.LoginAsync
                     (
                         Request(true),
                         row,
                         reporter,
                         (token, _) =>
                         {
                             loginTokens.Add(token);
                             return token == TOKEN ? Task.FromResult("ok") : throw Rejected();
                         },
                         CancellationToken.None
                     );

        Assert.Equal("ok", result);
        Assert.Equal(["old-token-BBBB", TOKEN], loginTokens);
        Assert.Equal([USER_ID], store.Cleared);
        Assert.Equal((USER_ID, TOKEN, (string?)null), Assert.Single(store.Saved));
        Assert.Equal(["stage:waitingWeGameLogin", "stage:preparing"], reporter.Entries);
        Assert.True(capture.Captured);
    }

    [Fact]
    public async Task ExistingRowWithEmptyNote_GetsRequestedNumberAsNote()
    {
        // 员工在界面版登录过这个号但没填备注: 上号请求带的是 QQ 号, 按账号名和备注都找不到
        store.Add(USER_ID, "", "old-token-BBBB");
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        var row = await Create().FindRowAsync(Request(true), reporter, CancellationToken.None);

        Assert.Equal(new CatWeGameRow(USER_ID, REQUESTED), row);
        Assert.Equal((USER_ID, TOKEN, (string?)REQUESTED), Assert.Single(store.Saved));
        Assert.Single(store.Rows);
    }

    #endregion

    #region 不进入等待登录的失败

    [Fact]
    public async Task FreshlyCapturedTokenRejected_DoesNotWaitAgain()
    {
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var capture = Create();
        var row     = await capture.FindRowAsync(Request(true), reporter, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => capture.LoginAsync<string>(Request(true), row, reporter, (_, _) => throw Rejected(), CancellationToken.None));

        Assert.Equal(CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        Assert.Equal("刚在 WeGame 里登录的这个号被盛趣拒绝了, 请重新上号: 第三方验证失败（返回码 -10742165）", ex.Message);
        Assert.Equal(1, environment.CaptureCount);
        Assert.Equal([USER_ID], store.Cleared);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NetworkErrorOnLogin_NeverWaitsForLogin(bool weGameLogin)
    {
        store.Add(USER_ID, REQUESTED, "old-token-BBBB");
        var capture = Create();
        var row     = await capture.FindRowAsync(Request(weGameLogin), reporter, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<CatLaunchException>
                 (() => capture.LoginAsync<string>(Request(weGameLogin), row, reporter, (_, _) => throw new HttpRequestException("连接超时"), CancellationToken.None));

        Assert.Equal(CatCodes.NETWORK_ERROR, ex.Code);
        Assert.Equal("连不上盛趣登录服务器, 稍后重试即可: 连接超时", ex.Message);
        Assert.Equal(0, environment.CaptureCount);
        Assert.Empty(store.Cleared);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RiskControlOnLogin_NeverWaitsForLogin(bool weGameLogin)
    {
        store.Add(USER_ID, REQUESTED, "old-token-BBBB");
        var capture = Create();
        var row     = await capture.FindRowAsync(Request(weGameLogin), reporter, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<CatLaunchException>
                 (
                     () => capture.LoginAsync<string>
                     (
                         Request(weGameLogin),
                         row,
                         reporter,
                         (_, _) => throw new LoginException((int)LoginExceptionCode.RiskEnvironment, "登录环境存在风险"),
                         CancellationToken.None
                     )
                 );

        Assert.Equal(CatCodes.RISK_CONTROL, ex.Code);
        Assert.Equal(0, environment.CaptureCount);
        Assert.Empty(store.Cleared);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmbiguousNote_NeverWaitsForLogin(bool weGameLogin)
    {
        store.Add("10000000000000001", "大号 123456", "t1-AAAAAA");
        store.Add("10000000000000002", "小号(123456)", "t2-AAAAAA");

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Request(weGameLogin), reporter, CancellationToken.None));

        Assert.Equal(weGameLogin ? CatCodes.WE_GAME_ACCOUNT_AMBIGUOUS : CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        Assert.Equal("DcMiniLauncher 里有多个 WeGame 号的备注写着 123456，请只留一个", ex.Message);
        Assert.Equal(0, environment.CaptureCount);
    }

    [Fact]
    public async Task CapturedUserBelongsToAnotherCustomer_IsRefused_AndNothingIsSaved()
    {
        store.Add(USER_ID, "654321", "other-token-CCCC");
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Request(true), reporter, CancellationToken.None));

        Assert.Equal(CatCodes.WE_GAME_ACCOUNT_MISMATCH, ex.Code);
        Assert.Equal("登录的 WeGame 账号已经绑定了客户 654321，请确认登录的是不是这个号", ex.Message);
        Assert.Empty(store.Saved);
        Assert.Equal("654321", store.Rows.Single().Note);
        Assert.Equal("other-token-CCCC", store.Tokens[USER_ID]);
    }

    [Fact]
    public async Task CapturedUserNotedWithFormerAccountName_FollowsTheRename_AndLogsIn()
    {
        store.Add(USER_ID, "654321", "other-token-CCCC");
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var request = Request(true) with { FormerAccountNames = ["654321"] };
        var capture = Create();

        var row = await capture.FindRowAsync(request, reporter, CancellationToken.None);
        await capture.LoginAsync(request, row, reporter, LoginOk, CancellationToken.None);

        Assert.Equal((USER_ID, TOKEN, (string?)REQUESTED), store.Saved.Single());
        Assert.Equal(REQUESTED, store.Rows.Single().Note);
        Assert.Equal([TOKEN], loginTokens);
    }

    [Fact]
    public async Task HandedOffTokenForRowNotedWithFormerAccountName_FollowsTheRename_WithoutWaitingForLogin()
    {
        store.Add(USER_ID, "张三 654321", "old-token-DDDD");
        var request = Handoff(false) with { FormerAccountNames = ["654321"] };

        var row = await Create().FindRowAsync(request, reporter, CancellationToken.None);

        Assert.Equal(USER_ID, row.UserName);
        Assert.Equal("张三 123456", store.Rows.Single().Note);
        Assert.Equal(HANDED, store.Tokens[USER_ID]);
        Assert.Equal(0, environment.CaptureCount);
    }

    [Fact]
    public async Task CapturedUserNotedWithUnrelatedNumber_IsStillRefused_EvenWithFormerAccountNames()
    {
        store.Add(USER_ID, "654321", "other-token-CCCC");
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        var ex = await Assert.ThrowsAsync<CatLaunchException>
                 (
                     () => Create().FindRowAsync(Request(true) with { FormerAccountNames = ["65432", "7654321"] }, reporter, CancellationToken.None)
                 );

        Assert.Equal(CatCodes.WE_GAME_ACCOUNT_MISMATCH, ex.Code);
        Assert.Empty(store.Saved);
        Assert.Equal("654321", store.Rows.Single().Note);
    }

    #region 按 Cat 客户游戏账号认

    private const string CAT_ACCOUNT   = "a383cefa-6e84-4063-9cb5-a5b8af18cf06";
    private const string OTHER_ACCOUNT = "11111111-2222-3333-4444-555555555555";
    private const string OTHER_USER    = "10000000000000009";

    private readonly FakeBindings bindings = new();

    private CatWeGameLoginCapture CreateBound() =>
        new(environment, store, redactor) { Bindings = bindings };

    private static CatLaunchRequest ForAccount(bool weGameLogin) =>
        Request(weGameLogin) with { CatAccountId = CAT_ACCOUNT };

    [Fact]
    public async Task RowBoundToTheGameAccount_IsUsed_EvenThoughItsNoteIsAnOldNumber()
    {
        // 账号写错过: 备注是旧号, 但这一行记在这个客户游戏账号下
        store.Add(USER_ID, "654321", "saved-token-EEEE");
        bindings.Map[USER_ID] = CAT_ACCOUNT;
        var capture = CreateBound();

        var row = await capture.FindRowAsync(ForAccount(true), reporter, CancellationToken.None);
        await capture.LoginAsync(ForAccount(true), row, reporter, LoginOk, CancellationToken.None);

        Assert.Equal(USER_ID, row.UserName);
        Assert.Equal(["saved-token-EEEE"], loginTokens);
        Assert.Equal(0, environment.CaptureCount);
    }

    [Fact]
    public async Task OldRowFoundByNote_GetsBoundToTheGameAccount()
    {
        store.Add(USER_ID, "老王 " + REQUESTED, "saved-token-EEEE");

        var row = await CreateBound().FindRowAsync(ForAccount(false), reporter, CancellationToken.None);

        Assert.Equal(USER_ID, row.UserName);
        Assert.Equal(CAT_ACCOUNT, bindings.Map[USER_ID]);
    }

    [Fact]
    public async Task Captured_IsBoundToTheGameAccount()
    {
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        await CreateBound().FindRowAsync(ForAccount(true), reporter, CancellationToken.None);

        Assert.Equal((USER_ID, TOKEN, (string?)REQUESTED), store.Saved.Single());
        Assert.Equal(CAT_ACCOUNT, bindings.Map[USER_ID]);
    }

    [Fact]
    public async Task CapturedUserOfThisGameAccount_WithAnOldNote_IsSaved_AndTheNoteFollows()
    {
        // 这一行没存令牌, 客户扫码登进来的就是记在这个客户游戏账号下的那个号
        store.Add(USER_ID, "654321", null);
        bindings.Map[USER_ID] = CAT_ACCOUNT;
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var capture = CreateBound();

        var row = await capture.FindRowAsync(ForAccount(true), reporter, CancellationToken.None);
        await capture.LoginAsync(ForAccount(true), row, reporter, LoginOk, CancellationToken.None);

        Assert.Equal([TOKEN], loginTokens);
        Assert.Equal(REQUESTED, store.Rows.Single().Note);
    }

    [Fact]
    public async Task CapturedUserBoundToAnotherGameAccount_IsRefused()
    {
        store.Add(USER_ID, "654321", null);
        bindings.Map[USER_ID] = OTHER_ACCOUNT;
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => CreateBound().FindRowAsync(ForAccount(true), reporter, CancellationToken.None));

        Assert.Equal(CatCodes.WE_GAME_ACCOUNT_MISMATCH, ex.Code);
        Assert.Empty(store.Saved);
        Assert.Equal(OTHER_ACCOUNT, bindings.Map[USER_ID]);
    }

    [Fact]
    public async Task CustomerSwitchedToAnotherQq_ScanIsTakenAndRebound()
    {
        // 这个客户游戏账号原来对着 OTHER_USER（备注是旧 QQ）, Cat 里改成了新 QQ, 客户扫的是新号
        store.Add(OTHER_USER, "654321", null);
        bindings.Map[OTHER_USER] = CAT_ACCOUNT;
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var capture = CreateBound();

        var row    = await capture.FindRowAsync(ForAccount(true), reporter, CancellationToken.None);
        var result = await capture.LoginAsync(ForAccount(true), row, reporter, LoginOk, CancellationToken.None);

        Assert.Equal("ok:" + TOKEN, result);
        Assert.Equal((USER_ID, TOKEN, (string?)REQUESTED), store.Saved.Single());
        Assert.Equal(CAT_ACCOUNT, bindings.Map[USER_ID]);
        Assert.False(bindings.Map.ContainsKey(OTHER_USER));
    }

    [Fact]
    public async Task SameNumber_DifferentWeGameAccountLoggedIn_IsStillRefused()
    {
        // Cat 里的号没变, 登进来的却是另一个 WeGame 号: 登错了号, 不换绑
        store.Add(OTHER_USER, REQUESTED, null);
        bindings.Map[OTHER_USER] = CAT_ACCOUNT;
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var capture = CreateBound();
        var row     = await capture.FindRowAsync(ForAccount(true), reporter, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => capture.LoginAsync(ForAccount(true), row, reporter, LoginOk, CancellationToken.None));

        Assert.Equal(CatCodes.WE_GAME_ACCOUNT_MISMATCH, ex.Code);
        Assert.Empty(store.Saved);
        Assert.Equal(CAT_ACCOUNT, bindings.Map[OTHER_USER]);
    }

    [Fact]
    public async Task HandedOffTokenOfThisGameAccount_IsTaken_EvenIfTheRowsNoteIsAnotherNumber()
    {
        // 服务器按客户游戏账号取的令牌: 本机那一行备注是旧号、也没记过客户游戏账号, 照样收下, 备注改成现在的号
        store.Add(USER_ID, "654321", "old-token-FFFF");
        var request = Handoff(false) with { CatAccountId = CAT_ACCOUNT };

        var row = await CreateBound().FindRowAsync(request, reporter, CancellationToken.None);

        Assert.Equal(USER_ID, row.UserName);
        Assert.Equal(HANDED, store.Tokens[USER_ID]);
        Assert.Equal(REQUESTED, store.Rows.Single().Note);
        Assert.Equal(CAT_ACCOUNT, bindings.Map[USER_ID]);
    }

    [Fact]
    public async Task HandedOffTokenForAUserOfAnotherGameAccount_IsNotUsed()
    {
        store.Add(USER_ID, "654321", "old-token-FFFF");
        bindings.Map[USER_ID] = OTHER_ACCOUNT;

        await Assert.ThrowsAsync<CatLaunchException>(() => CreateBound().FindRowAsync(Handoff(false) with { CatAccountId = CAT_ACCOUNT }, reporter, CancellationToken.None));

        Assert.Equal("old-token-FFFF", store.Tokens[USER_ID]);
    }

    [Fact]
    public void FileBindings_MapBothWays_AndOneGameAccountKeepsOneUser()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cat-bindings-" + Guid.NewGuid().ToString("N"));

        try
        {
            var files = new CatWeGameBindings(dir);
            files.Bind(USER_ID, CAT_ACCOUNT.ToUpperInvariant());
            Assert.Equal(CAT_ACCOUNT, files.AccountOf(USER_ID));
            Assert.Equal(USER_ID, files.UserOf(CAT_ACCOUNT));

            files.Bind(OTHER_USER, CAT_ACCOUNT);
            Assert.Null(files.AccountOf(USER_ID));
            Assert.Equal(OTHER_USER, files.UserOf(CAT_ACCOUNT));

            files.Bind("..\\evil", CAT_ACCOUNT);
            files.Bind(USER_ID, "not-a-guid");
            Assert.Single(Directory.GetFiles(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    private sealed class FakeBindings : ICatWeGameBindings
    {
        public Dictionary<string, string> Map { get; } = new(StringComparer.Ordinal);

        public string? AccountOf(string userId) => Map.GetValueOrDefault(userId);

        public string? UserOf(string catAccountId) => Map.FirstOrDefault(x => x.Value == catAccountId).Key;

        public void Bind(string userId, string catAccountId)
        {
            foreach (var other in Map.Where(x => x.Value == catAccountId && x.Key != userId).Select(x => x.Key).ToArray())
                Map.Remove(other);

            Map[userId] = catAccountId;
        }
    }

    #endregion

    [Theory]
    [InlineData("1074519575", "1074519475", "1074519575", "1074519475")]
    [InlineData("QQ 1074519575 小号", "1074519475", "1074519575", "QQ 1074519475 小号")]
    [InlineData("10745195750", "1074519475", "1074519575", null)]
    [InlineData("Alice", "bob", "alice", "bob")]
    [InlineData("Alice 2", "bob", "alice", null)]
    [InlineData("", "1074519475", "1074519575", null)]
    public void RenamedWeGameNote_OnlyReplacesAWholeFormerName(string note, string requested, string former, string? expected)
    {
        Assert.Equal(expected, CatRealGameRunner.RenamedWeGameNote(note, requested, [former]));
    }

    [Fact]
    public async Task CapturedUserIsNotTheRowBoundToThisNumber_IsRefused_AndNothingIsSaved()
    {
        store.Add(USER_ID, REQUESTED, null);
        environment.Result = new WeGameCaptureResult("10000000000000009", TOKEN);
        var capture = Create();
        var row     = await capture.FindRowAsync(Request(true), reporter, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => capture.LoginAsync(Request(true), row, reporter, LoginOk, CancellationToken.None));

        Assert.Equal(CatCodes.WE_GAME_ACCOUNT_MISMATCH, ex.Code);
        Assert.Equal("登录的 WeGame 账号不是 DcMiniLauncher 里记着 123456 的那一个，请确认登录的是不是这个号", ex.Message);
        Assert.Empty(store.Saved);
        Assert.Empty(loginTokens);
        Assert.Single(store.Rows);
    }

    [Fact]
    public async Task AnotherWaitInProgressOnThisMachine_ReportsBusy_WithoutTouchingWeGame()
    {
        environment.Failure = new WeGameCapturePipeBusyException(new IOException("All pipe instances are busy."));

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Request(true), reporter, CancellationToken.None));

        Assert.Equal(CatCodes.WE_GAME_LOGIN_BUSY, ex.Code);
        Assert.Equal("这台电脑正在等另一个 WeGame 号登录，请先完成或取消那一个", ex.Message);

        // 没轮到自己: 不结束 WeGame 客户端（那会打断正在等的那个号）, 不报等待
        Assert.Empty(environment.Calls);
        Assert.Empty(reporter.Entries);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task NobodyLogsIn_TimesOut()
    {
        var capture = new CatWeGameLoginCapture(environment, store, redactor) { LoginTimeout = TimeSpan.FromMilliseconds(100) };

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => capture.FindRowAsync(Request(true), reporter, CancellationToken.None)).WaitAsync(Timeout);

        Assert.Equal(CatCodes.WE_GAME_LOGIN_TIMEOUT, ex.Code);
        Assert.StartsWith("WeGame 等了 ", ex.Message);
        Assert.EndsWith(" 分钟没有登录，请重新上号", ex.Message);
        Assert.Equal(["stage:waitingWeGameLogin"], reporter.Entries);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public void DefaultTimeout_IsTenMinutes()
    {
        var capture = Create();

        Assert.Equal(TimeSpan.FromMinutes(10), capture.LoginTimeout);
        Assert.Equal("WeGame 等了 10 分钟没有登录，请重新上号", CatWeGameLoginCapture.TimeoutMessage(capture.LoginTimeout));
    }

    [Fact]
    public async Task CloseWhileWaiting_IsCancelled_NotAFailure()
    {
        using var close = new CancellationTokenSource();
        var run = Create().FindRowAsync(Request(true), reporter, close.Token);

        await environment.Waiting.Task.WaitAsync(Timeout);
        Assert.False(run.IsCompleted);
        await close.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run).WaitAsync(Timeout);
        Assert.Equal(["stage:waitingWeGameLogin"], reporter.Entries);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task GameDirectoryNotConfigured_ReportsInvalidGamePath_WithoutLaunchingWeGame()
    {
        environment.SdologinDir = null;

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Request(true), reporter, CancellationToken.None));

        Assert.Equal(CatCodes.INVALID_GAME_PATH, ex.Code);
        Assert.Equal("DcMiniLauncher 设置里的 WeGame 版游戏目录无效, 请在界面版「设置」里重新选择", ex.Message);
        Assert.Equal(0, environment.CaptureCount);
        Assert.Empty(environment.Calls);
        Assert.Empty(reporter.Entries);
    }

    [Fact]
    public async Task VersionDllNotWritable_ReportsSetupRequired_WithoutElevation()
    {
        environment.Failure = new VersionDllPermissionDeniedException(@"X:\res\version.dll", @"X:\game\sdo\sdologin\version.dll", new UnauthorizedAccessException());

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Request(true), reporter, CancellationToken.None));

        Assert.Equal(CatCodes.WE_GAME_SETUP_REQUIRED, ex.Code);
        Assert.Equal("请用管理员身份打开一次 DcMiniLauncher 界面版完成 WeGame 设置", ex.Message);
        Assert.Empty(environment.Calls);
        Assert.Empty(reporter.Entries);
    }

    [Fact]
    public async Task StoppingWeGameClientFails_StillWaitsForLogin()
    {
        environment.StopFailure = new InvalidOperationException("拒绝访问");
        environment.Result      = new WeGameCaptureResult(USER_ID, TOKEN);

        var row = await Create().FindRowAsync(Request(true), reporter, CancellationToken.None);

        Assert.Equal(USER_ID, row.UserName);
    }

    [Fact]
    public async Task CapturedToken_IsRedacted()
    {
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        await Create().FindRowAsync(Request(true), reporter, CancellationToken.None);

        Assert.Equal("登录信息 ***", redactor.Redact($"登录信息 {TOKEN}"));
    }

    #endregion

    #region 旧请求（不带 weGameLogin）

    [Fact]
    public async Task Legacy_NoRow_FailsWithTheOriginalMessage()
    {
        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Request(false), reporter, CancellationToken.None));

        Assert.Equal(CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        Assert.Equal
        (
            "DcMiniLauncher 账号库里没有这个 WeGame 号：先在这台电脑的 DcMiniLauncher 界面版里登录一次，并把这个号的备注填上客户的 QQ 号或手机号（123456）",
            ex.Message
        );
        AssertNeverTouchedWeGame();
    }

    [Fact]
    public async Task Legacy_RowWithoutToken_FailsWithTheOriginalMessage()
    {
        store.Add(USER_ID, REQUESTED, null);
        var capture = Create();
        var row     = await capture.FindRowAsync(Request(false), reporter, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => capture.LoginAsync(Request(false), row, reporter, LoginOk, CancellationToken.None));

        Assert.Equal(CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        Assert.Equal($"这个 WeGame 号还没在这台电脑登录过, {UI_HINT}", ex.Message);
        Assert.Empty(loginTokens);
        AssertNeverTouchedWeGame();
    }

    [Fact]
    public async Task Legacy_RejectedToken_IsCleared_AndFailsWithTheOriginalMessage()
    {
        store.Add(USER_ID, REQUESTED, "old-token-BBBB");
        var capture = Create();
        var row     = await capture.FindRowAsync(Request(false), reporter, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => capture.LoginAsync<string>(Request(false), row, reporter, (_, _) => throw Rejected(), CancellationToken.None));

        Assert.Equal(CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        Assert.Equal($"这个 WeGame 号的登录已失效, {UI_HINT}: 第三方验证失败（返回码 -10742165）", ex.Message);
        Assert.Equal([USER_ID], store.Cleared);
        AssertNeverTouchedWeGame();
    }

    [Fact]
    public async Task Legacy_SavedTokenStillWorks_LogsInDirectly()
    {
        store.Add(USER_ID, REQUESTED, "old-token-BBBB");
        var capture = Create();
        var row     = await capture.FindRowAsync(Request(false), reporter, CancellationToken.None);

        Assert.Equal("ok:old-token-BBBB", await capture.LoginAsync(Request(false), row, reporter, LoginOk, CancellationToken.None));
        AssertNeverTouchedWeGame();
    }

    [Fact]
    public async Task SavedTokenStillWorks_WithWeGameLogin_DoesNotOpenWeGame()
    {
        store.Add(USER_ID, REQUESTED, "old-token-BBBB");
        var capture = Create();
        var row     = await capture.FindRowAsync(Request(true), reporter, CancellationToken.None);

        Assert.Equal("ok:old-token-BBBB", await capture.LoginAsync(Request(true), row, reporter, LoginOk, CancellationToken.None));
        AssertNeverTouchedWeGame();
        Assert.False(capture.Captured);
    }

    #endregion

    #region 工作台下发的登录信息

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handoff_NoRow_CreatesRowWithRequestedNumberAsNote_AndLogsInWithoutWeGame(bool weGameLogin)
    {
        var capture = Create();

        var row    = await capture.FindRowAsync(Handoff(weGameLogin), reporter, CancellationToken.None);
        var result = await capture.LoginAsync(Handoff(weGameLogin), row, reporter, LoginOk, CancellationToken.None);

        Assert.Equal(new CatWeGameRow(USER_ID, REQUESTED), row);
        Assert.Equal((USER_ID, HANDED, (string?)REQUESTED), Assert.Single(store.Saved));
        Assert.Equal("ok:" + HANDED, result);
        Assert.Equal([HANDED], loginTokens);
        Assert.Empty(store.Cleared);
        Assert.Equal(0, environment.CaptureCount);
        Assert.Empty(environment.Calls);
        Assert.Empty(reporter.Entries);
        Assert.False(capture.Captured);
    }

    [Fact]
    public async Task Handoff_RowFoundByNote_WithAnotherToken_IsUpdated_AndKeepsItsNote()
    {
        store.Add(USER_ID, "老王 QQ123456", "old-token-BBBB");
        var capture = Create();

        var row = await capture.FindRowAsync(Handoff(true), reporter, CancellationToken.None);

        Assert.Equal("ok:" + HANDED, await capture.LoginAsync(Handoff(true), row, reporter, LoginOk, CancellationToken.None));
        Assert.Equal((USER_ID, HANDED, (string?)null), Assert.Single(store.Saved));
        Assert.Equal(new CatWeGameRow(USER_ID, "老王 QQ123456"), Assert.Single(store.Rows));
        Assert.Equal(0, environment.CaptureCount);
    }

    [Fact]
    public async Task Handoff_RowWithoutToken_IsFilled()
    {
        store.Add(USER_ID, REQUESTED, null);
        var capture = Create();

        var row = await capture.FindRowAsync(Handoff(false), reporter, CancellationToken.None);

        Assert.Equal("ok:" + HANDED, await capture.LoginAsync(Handoff(false), row, reporter, LoginOk, CancellationToken.None));
        Assert.Equal((USER_ID, HANDED, (string?)null), Assert.Single(store.Saved));
    }

    [Fact]
    public async Task Handoff_SameTokenAlreadySaved_IsNotWritten()
    {
        store.Add(USER_ID, REQUESTED, HANDED);
        var capture = Create();

        var row = await capture.FindRowAsync(Handoff(true), reporter, CancellationToken.None);

        Assert.Equal("ok:" + HANDED, await capture.LoginAsync(Handoff(true), row, reporter, LoginOk, CancellationToken.None));
        Assert.Empty(store.Saved);
        Assert.Equal(0, environment.CaptureCount);
    }

    [Fact]
    public async Task Handoff_RowWithEmptyNote_GetsRequestedNumberAsNote()
    {
        store.Add(USER_ID, "", "old-token-BBBB");
        var capture = Create();

        var row = await capture.FindRowAsync(Handoff(false), reporter, CancellationToken.None);

        Assert.Equal(new CatWeGameRow(USER_ID, REQUESTED), row);
        Assert.Equal((USER_ID, HANDED, (string?)REQUESTED), Assert.Single(store.Saved));
        Assert.Equal("ok:" + HANDED, await capture.LoginAsync(Handoff(false), row, reporter, LoginOk, CancellationToken.None));
    }

    [Fact]
    public async Task Handoff_RequestedNumberBoundToAnotherUser_IsNotUsed()
    {
        store.Add("10000000000000009", "QQ123456", "other-token-CCCC");
        var capture = Create();

        var row = await capture.FindRowAsync(Handoff(true), reporter, CancellationToken.None);

        // 照本机原有的行和登录信息走
        Assert.Equal("10000000000000009", row.UserName);
        Assert.Equal("ok:other-token-CCCC", await capture.LoginAsync(Handoff(true), row, reporter, LoginOk, CancellationToken.None));
        Assert.Empty(store.Saved);
        Assert.False(store.Tokens.ContainsKey(USER_ID));
    }

    [Fact]
    public async Task Handoff_UserRowBelongsToAnotherCustomer_IsNotUsed()
    {
        store.Add(USER_ID, "654321", "other-token-CCCC");

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Handoff(false), reporter, CancellationToken.None));

        // 与没下发时一样: 账号库里找不到这个号
        Assert.Equal(CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        Assert.StartsWith("DcMiniLauncher 账号库里没有这个 WeGame 号", ex.Message);
        Assert.Empty(store.Saved);
        Assert.Equal(new CatWeGameRow(USER_ID, "654321"), Assert.Single(store.Rows));
        Assert.Equal("other-token-CCCC", store.Tokens[USER_ID]);
    }

    [Fact]
    public async Task Handoff_AmbiguousNote_IsNotUsed()
    {
        store.Add("10000000000000002", "大号 123456", "t1-AAAAAA");
        store.Add("10000000000000003", "小号(123456)", "t2-AAAAAA");

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Handoff(true), reporter, CancellationToken.None));

        Assert.Equal(CatCodes.WE_GAME_ACCOUNT_AMBIGUOUS, ex.Code);
        Assert.Empty(store.Saved);
        Assert.Equal(2, store.Rows.Count);
        Assert.Equal(0, environment.CaptureCount);
    }

    [Fact]
    public async Task Handoff_TokenRejected_IsCleared_ThenWaitsForLogin_AndSavesTheNewOne()
    {
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);
        var capture = Create();

        var row = await capture.FindRowAsync(Handoff(true), reporter, CancellationToken.None);
        var result = await capture.LoginAsync
                     (
                         Handoff(true),
                         row,
                         reporter,
                         (token, _) =>
                         {
                             loginTokens.Add(token);
                             return token == TOKEN ? Task.FromResult("ok") : throw Rejected();
                         },
                         CancellationToken.None
                     );

        Assert.Equal("ok", result);
        Assert.Equal([HANDED, TOKEN], loginTokens);
        Assert.Equal([USER_ID], store.Cleared);
        Assert.Equal([(USER_ID, HANDED, (string?)REQUESTED), (USER_ID, TOKEN, (string?)null)], store.Saved);
        Assert.Equal(TOKEN, store.Tokens[USER_ID]);
        Assert.Equal(1, environment.CaptureCount);
        Assert.Equal(["stage:waitingWeGameLogin", "stage:preparing"], reporter.Entries);
    }

    [Fact]
    public async Task Handoff_TokenRejected_WithoutWeGameLogin_IsClearedAndFails()
    {
        var capture = Create();
        var row     = await capture.FindRowAsync(Handoff(false), reporter, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => capture.LoginAsync<string>(Handoff(false), row, reporter, (_, _) => throw Rejected(), CancellationToken.None));

        Assert.Equal(CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        Assert.Equal([USER_ID], store.Cleared);
        Assert.Equal(0, environment.CaptureCount);
    }

    [Fact]
    public async Task Handoff_SaveFails_FallsBackToTheSavedToken()
    {
        store.Add(USER_ID, REQUESTED, "old-token-BBBB");
        store.SaveFailure = new InvalidOperationException("登录信息加密失败");
        var capture = Create();

        var row = await capture.FindRowAsync(Handoff(true), reporter, CancellationToken.None);

        Assert.Equal(new CatWeGameRow(USER_ID, REQUESTED), row);
        Assert.Equal("ok:old-token-BBBB", await capture.LoginAsync(Handoff(true), row, reporter, LoginOk, CancellationToken.None));
        Assert.Equal(0, environment.CaptureCount);
    }

    [Fact]
    public async Task Handoff_SaveFails_WithoutRow_KeepsTheOriginalFlow()
    {
        store.SaveFailure = new InvalidOperationException("登录信息加密失败");

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => Create().FindRowAsync(Handoff(false), reporter, CancellationToken.None));

        Assert.Equal(CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        Assert.Empty(store.Rows);
    }

    [Fact]
    public async Task Handoff_TokenNeverWrittenToTheLog()
    {
        using var logs = new CapturedLogs();

        // 新建
        await Create().FindRowAsync(Handoff(false), reporter, CancellationToken.None);

        // 对不上
        var conflicting = new FakeStore();
        conflicting.Add("10000000000000009", REQUESTED, "other-token-CCCC");
        await new CatWeGameLoginCapture(environment, conflicting, redactor).FindRowAsync(Handoff(false), reporter, CancellationToken.None);

        // 写库出错
        var failing = new FakeStore { SaveFailure = new InvalidOperationException("登录信息加密失败") };
        failing.Add(USER_ID, REQUESTED, "old-token-BBBB");
        await new CatWeGameLoginCapture(environment, failing, redactor).FindRowAsync(Handoff(false), reporter, CancellationToken.None);

        Assert.Contains("工作台下发的 WeGame 登录信息", logs.All);
        Assert.DoesNotContain(HANDED, logs.All);
    }

    [Fact]
    public async Task Handoff_LaunchLog_OnlySaysTheTokenWasHandedOff()
    {
        using var logs = new CapturedLogs();
        var runner = new FakeGameRunner();
        var host   = new CatLaunchHost(runner, (_, _) => Task.CompletedTask, new CatLogRedactor());

        Assert.True(host.Launch(new CatLaunchParams("op1", REQUESTED, false, null, Platform: "weGame", WeGameToken: HANDED, WeGameAccountId: USER_ID)).Accepted);
        await runner.Started.Task.WaitAsync(Timeout);
        runner.Finish.TrySetResult(0);

        Assert.Contains("下发 WeGame 登录信息=\"带了\"", logs.All);
        Assert.DoesNotContain(HANDED, logs.All);
    }

    [Fact]
    public async Task Store_Handoff_CreatesRow_LikeTheOneTheUiCreates_AndLogsInWithIt()
    {
        using var library = await TempLibrary.CreateAsync();
        var accountStore = new CatWeGameAccountStore(library.Manager);
        var capture      = new CatWeGameLoginCapture(environment, accountStore, redactor);

        var row = await capture.FindRowAsync(Handoff(true), reporter, CancellationToken.None);

        Assert.Equal(new CatWeGameRow(USER_ID, REQUESTED), row);
        Assert.Equal(USER_ID, accountStore.GetAccount(row).UserName);
        Assert.Equal("ok:" + HANDED, await capture.LoginAsync(Handoff(true), row, reporter, LoginOk, CancellationToken.None));
        Assert.Equal(0, environment.CaptureCount);

        var saved = library.Reopen().FindAccount(USER_ID, XIVAccountType.WeGame)!;
        Assert.Equal(REQUESTED, saved.UserDefinedName);
        Assert.Equal(USER_ID, saved.WeGameLoginAccount);
        Assert.True(saved.QuickLoginEnabled);
        Assert.False(saved.DeviceProfileDynamicEnabled);
        Assert.Equal(HANDED, await library.Manager.Decrypt(saved.WeGameQuickLoginSecret));
    }

    [Fact]
    public async Task Store_Handoff_UpdatesRowAddedByAnotherProcess_AndRejectedTokenIsCleared()
    {
        using var library = await TempLibrary.CreateAsync();
        var accountStore = new CatWeGameAccountStore(library.Manager);
        Assert.Empty(accountStore.ListRows());

        // 本进程加载之后, 界面版登录了这个号并填了备注
        var ui       = library.Reopen();
        var existing = NewAccount(USER_ID, XIVAccountType.WeGame, "老王 QQ123456");
        existing.WeGameQuickLoginSecret = await ui.Encrypt("old-token-BBBB");
        ui.AddAccount(existing);

        var capture = new CatWeGameLoginCapture(environment, accountStore, redactor);
        var row     = await capture.FindRowAsync(Handoff(false), reporter, CancellationToken.None);

        Assert.Equal(new CatWeGameRow(USER_ID, "老王 QQ123456"), row);
        Assert.Equal(HANDED, await library.Manager.Decrypt(library.Reopen().FindAccount(USER_ID, XIVAccountType.WeGame)!.WeGameQuickLoginSecret));

        var ex = await Assert.ThrowsAsync<CatLaunchException>(() => capture.LoginAsync<string>(Handoff(false), row, reporter, (_, _) => throw Rejected(), CancellationToken.None));

        Assert.Equal(CatCodes.AUTHORIZATION_REQUIRED, ex.Code);
        var cleared = library.Reopen().FindAccount(USER_ID, XIVAccountType.WeGame)!;
        Assert.Null(cleared.WeGameQuickLoginSecret);
        Assert.Equal("老王 QQ123456", cleared.UserDefinedName);
    }

    #endregion

    #region 账号库（临时目录里的真实实现）

    [Fact]
    public async Task Store_SavesNewRow_LikeTheOneTheUiCreates_AndLeavesOtherRowsAlone()
    {
        using var library = await TempLibrary.CreateAsync();
        library.Manager.AddAccount(NewAccount("sdoUser", XIVAccountType.Sdo, "别的号"));

        var accountStore = new CatWeGameAccountStore(library.Manager);
        Assert.Empty(accountStore.ListRows());
        Assert.Empty(accountStore.ReloadRows());

        var row = await accountStore.SaveCapturedAsync(USER_ID, TOKEN, REQUESTED);

        Assert.Equal(new CatWeGameRow(USER_ID, REQUESTED), row);
        Assert.Equal(TOKEN, await accountStore.ReadTokenAsync(row));

        // 另开一个账号库实例（当作界面版或下一次上号的进程）也读得到
        var reopened = library.Reopen();
        var saved    = reopened.FindAccount(USER_ID, XIVAccountType.WeGame)!;
        Assert.Equal(REQUESTED, saved.UserDefinedName);
        Assert.Equal(USER_ID, saved.WeGameLoginAccount);
        Assert.True(saved.QuickLoginEnabled);
        Assert.False(saved.DeviceProfileDynamicEnabled);
        Assert.False(string.IsNullOrEmpty(saved.WeGameQuickLoginSecret));
        Assert.Equal($"{USER_ID}|WeGame", saved.ID);

        var other = reopened.FindAccount("sdoUser", XIVAccountType.Sdo)!;
        Assert.Equal("别的号", other.UserDefinedName);
        Assert.Equal(0, other.SortOrder);
        Assert.Equal(2, reopened.Accounts.Count);

        // 下一次上号按备注找得到这一行
        var nextStore = new CatWeGameAccountStore(reopened);
        Assert.Equal(row, Assert.Single(nextStore.ListRows()));
    }

    [Fact]
    public async Task Store_UpdatesRowAddedByAnotherProcess_AndKeepsItsNoteWhenAsked()
    {
        using var library = await TempLibrary.CreateAsync();
        var accountStore = new CatWeGameAccountStore(library.Manager);
        Assert.Empty(accountStore.ListRows());

        // 本进程加载之后, 界面版登录了这个号并填了备注
        var ui = library.Reopen();
        ui.AddAccount(NewAccount(USER_ID, XIVAccountType.WeGame, "老王 QQ123456"));

        var reloaded = Assert.Single(accountStore.ReloadRows());
        Assert.Equal(new CatWeGameRow(USER_ID, "老王 QQ123456"), reloaded);

        await accountStore.SaveCapturedAsync(USER_ID, TOKEN, null);

        var saved = library.Reopen().FindAccount(USER_ID, XIVAccountType.WeGame)!;
        Assert.Equal("老王 QQ123456", saved.UserDefinedName);
        Assert.Equal(TOKEN, await library.Manager.Decrypt(saved.WeGameQuickLoginSecret));
    }

    [Fact]
    public async Task Store_ClearToken_OnlyClearsTheTokenItRead()
    {
        using var library = await TempLibrary.CreateAsync();
        var existing = NewAccount(USER_ID, XIVAccountType.WeGame, REQUESTED);
        existing.WeGameQuickLoginSecret = "old-token-BBBB";
        library.Manager.AddAccount(existing);

        var accountStore = new CatWeGameAccountStore(library.Manager);
        var row          = Assert.Single(accountStore.ListRows());
        Assert.Equal("old-token-BBBB", await accountStore.ReadTokenAsync(row));

        // 期间界面版存了新的: 不清
        var ui     = library.Reopen();
        var uiSide = ui.FindAccount(USER_ID, XIVAccountType.WeGame)!;
        uiSide.WeGameQuickLoginSecret = "new-token-from-ui";
        ui.Save(uiSide);

        accountStore.ClearToken(row);
        Assert.Equal("new-token-from-ui", library.Reopen().FindAccount(USER_ID, XIVAccountType.WeGame)!.WeGameQuickLoginSecret);

        // 读到的就是被拒的那一枚: 清掉, 备注还在
        Assert.Equal("new-token-from-ui", await accountStore.ReadTokenAsync(row));
        accountStore.ClearToken(row);

        var cleared = library.Reopen().FindAccount(USER_ID, XIVAccountType.WeGame)!;
        Assert.Null(cleared.WeGameQuickLoginSecret);
        Assert.Equal(REQUESTED, cleared.UserDefinedName);
    }

    #endregion

    #region 硬件自动登录接入 afterLaunch

    [Fact]
    public async Task HwLogin_QqPassword_WithChip_RunsFlow_AndFallsBackWhenNoChip()
    {
        // 接了硬件键鼠, 但探测不到芯片（OpenResult=false）: 走硬件登录分支, 退回员工手动并报原因
        var keyboard = new StubHidKeyboard { OpenResult = false };
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        var capture = new CatWeGameLoginCapture(environment, store, redactor)
        {
            Screen     = new StubWeGameScreen(),
            Keyboard   = keyboard,
            Foreground = new StubWeGameForeground()
        };

        await capture.FindRowAsync(HwRequest(null), reporter, CancellationToken.None).WaitAsync(Timeout);

        Assert.True(keyboard.TryOpenCount >= 1);
        Assert.Contains(reporter.HwFallbacks, r => r.Contains("未接硬件键鼠"));
    }

    [Fact]
    public async Task HwLogin_NotTriggered_ForScanLogin()
    {
        // QQ 扫码（带 weGameScan）: 不走硬件登录, 照旧用观察器, 不碰硬件、不报退回手动
        var keyboard = new StubHidKeyboard();
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        var capture = new CatWeGameLoginCapture(environment, store, redactor)
        {
            Screen     = new StubWeGameScreen(),
            Keyboard   = keyboard,
            Foreground = new StubWeGameForeground()
        };

        await capture.FindRowAsync(HwRequest(CatWeGameScan.Qq), reporter, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(0, keyboard.TryOpenCount);
        Assert.Empty(reporter.HwFallbacks);
    }

    [Fact]
    public async Task HwLogin_NotTriggered_WithoutPassword()
    {
        // 没下发密码: 不走硬件登录（与加这个功能之前一样）
        var keyboard = new StubHidKeyboard();
        environment.Result = new WeGameCaptureResult(USER_ID, TOKEN);

        var capture = new CatWeGameLoginCapture(environment, store, redactor)
        {
            Screen     = new StubWeGameScreen(),
            Keyboard   = keyboard,
            Foreground = new StubWeGameForeground()
        };

        await capture.FindRowAsync(Request(true), reporter, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(0, keyboard.TryOpenCount);
        Assert.Empty(reporter.HwFallbacks);
    }

    private static CatLaunchRequest HwRequest(CatWeGameScan? scan) =>
        Request(true) with { Password = new CatSecret("pw1234Ab"), WeGameScan = scan };

    #endregion

    private CatWeGameLoginCapture Create() =>
        new(environment, store, redactor);

    private static CatLaunchRequest Request(bool weGameLogin) =>
        new("op", REQUESTED, false, null, Platform: XIVAccountType.WeGame, WeGameLogin: weGameLogin);

    private static CatLaunchRequest Handoff(bool weGameLogin) =>
        Request(weGameLogin) with { WeGameToken = new CatSecret(HANDED), WeGameAccountId = USER_ID };

    private Task<string> LoginOk(string token, CancellationToken cancellationToken)
    {
        loginTokens.Add(token);
        return Task.FromResult("ok:" + token);
    }

    private static LoginException Rejected() =>
        new((int)LoginExceptionCode.ThirdPartyVerificationFailed, "第三方验证失败");

    private void AssertNeverTouchedWeGame()
    {
        Assert.Equal(0, environment.CaptureCount);
        Assert.Empty(environment.Calls);
        Assert.Empty(reporter.Entries);
        Assert.Empty(store.Saved);
        Assert.Equal(0, store.ReloadCount);
    }

    private static XIVAccount NewAccount(string userName, XIVAccountType type, string note)
    {
        var account = new XIVAccount
        {
            AccountType        = type,
            SdoLoginAccount    = userName,
            WeGameLoginAccount = userName,
            UserDefinedName    = note
        };
        account.GenerateID();
        return account;
    }

    /// <summary>
    ///     假的本机环境: 不拉起 WeGame、不结束任何进程; 没给结果时一直等到被取消
    /// </summary>
    private sealed class FakeEnvironment : ICatWeGameLoginEnvironment
    {
        public string? SdologinDir { get; set; } = @"X:\fake\FF14\sdo\sdologin";

        public WeGameCaptureResult? Result { get; set; }

        public Exception? Failure { get; set; }

        public Exception? StopFailure { get; set; }

        public List<string> Calls { get; } = [];

        public int CaptureCount { get; private set; }

        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? FindSdologinDir() => SdologinDir;

        public void StopWeGameClient()
        {
            Calls.Add("stop");

            if (StopFailure != null)
                throw StopFailure;
        }

        public async Task<WeGameCaptureResult> CaptureAsync(string sdologinDir, Action beforeLaunch, Action afterLaunch, CancellationToken cancellationToken)
        {
            CaptureCount++;
            Assert.Equal(SdologinDir, sdologinDir);

            // 与真实实现同一个顺序: 先占住管道（占不到或写不进目录就在这里失败）, 再结束客户端、拉起 WeGame
            if (Failure != null)
                throw Failure;

            beforeLaunch();
            Calls.Add("launch");
            afterLaunch();
            Waiting.TrySetResult();

            if (Result != null)
                return Result;

            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("不会走到这里");
        }
    }

    /// <summary>
    ///     内存里的假账号库
    /// </summary>
    private sealed class FakeStore : ICatWeGameAccountStore
    {
        public List<CatWeGameRow> Rows { get; } = [];

        public Dictionary<string, string?> Tokens { get; } = new(StringComparer.Ordinal);

        public List<(string UserId, string Token, string? Note)> Saved { get; } = [];

        public List<string> Cleared { get; } = [];

        public int ReloadCount { get; private set; }

        public int ReadTokenCount { get; private set; }

        public Exception? SaveFailure { get; set; }

        public void Add(string userName, string? note, string? token)
        {
            Rows.Add(new CatWeGameRow(userName, note));
            Tokens[userName] = token;
        }

        public IReadOnlyList<CatWeGameRow> ListRows() => Rows.ToArray();

        public IReadOnlyList<CatWeGameRow> ReloadRows()
        {
            ReloadCount++;
            return Rows.ToArray();
        }

        public Task<string?> ReadTokenAsync(CatWeGameRow row)
        {
            ReadTokenCount++;
            return Task.FromResult(Tokens.GetValueOrDefault(row.UserName));
        }

        public void ClearToken(CatWeGameRow row)
        {
            Cleared.Add(row.UserName);
            Tokens[row.UserName] = null;
        }

        public Task<CatWeGameRow> SaveCapturedAsync(string userId, string token, string? note)
        {
            if (SaveFailure != null)
                throw SaveFailure;

            Saved.Add((userId, token, note));

            var index = Rows.FindIndex(x => x.UserName == userId);
            var row   = new CatWeGameRow(userId, note ?? (index < 0 ? null : Rows[index].Note));

            if (index < 0)
                Rows.Add(row);
            else
                Rows[index] = row;

            Tokens[userId] = token;
            return Task.FromResult(row);
        }
    }

    /// <summary>
    ///     临时目录里的账号库, 不加密（不碰系统凭据管理器）
    /// </summary>
    private sealed class TempLibrary : IDisposable
    {
        private readonly string roamingPath = Path.Combine(Path.GetTempPath(), "dml-wegame-login-tests", Guid.NewGuid().ToString("N"));

        private TempLibrary() =>
            Directory.CreateDirectory(roamingPath);

        public CatAccounts Manager { get; private set; } = null!;

        public static async Task<TempLibrary> CreateAsync()
        {
            var library = new TempLibrary();
            library.Manager = CatAccounts.Open(new SettingsStore(), AppPaths.Create(library.roamingPath));
            Assert.True((await library.Manager.ChangeCredTypeAsync(CredType.NoEncryption)).Succeeded);
            return library;
        }

        public CatAccounts Reopen() =>
            CatAccounts.Open(new SettingsStore(), AppPaths.Create(roamingPath));

        public void Dispose()
        {
            try
            {
                Directory.Delete(roamingPath, true);
            }
            catch (Exception)
            {
                // 数据库连接由终结器释放, 目录可能暂时删不掉
            }
        }

        private sealed class SettingsStore : IAccountSettingsStore
        {
            public string CurrentAccountID { get; set; } = string.Empty;
        }
    }
}
