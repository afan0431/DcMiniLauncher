using System.IO;
using XIVLauncher.Core;
using XIVLauncher.Game.International;
using XIVLauncher.Settings;
using Xunit;

namespace XIVLauncher.Test.International;

public sealed class InternationalSettingsTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("dml-intl-settings-");

    private string ConfigPath => Path.Combine(directory.FullName, AppPaths.CONFIG_FILE_NAME);

    private string LegacyConfigPath => Path.Combine(directory.FullName, AppPaths.LEGACY_CONFIG_FILE_NAME);

    public void Dispose()
    {
        try
        {
            directory.Delete(true);
        }
        catch
        {
            // ignored
        }
    }

    private JsonSettingsStore OpenStore()
    {
        var store = new JsonSettingsStore(AppPaths.Create(directory.FullName));
        store.Load();
        return store;
    }

    [Fact]
    public void OldConfigWithoutInternationalFields_LoadsWithDefaults_AndKeepsDomesticValues()
    {
        // 加这两项之前的配置文件（也是官方启动器写出来的样子）, 首次加载时迁移到新结构
        File.WriteAllText(LegacyConfigPath, "{ \"GamePath\": \"D:\\\\FF14\", \"WeGamePath\": \"E:\\\\WeGame\\\\FF14\", \"FastLogin\": false, \"MinionId\": \"someone\" }");

        var settings = OpenStore().Settings;

        Assert.Null(settings.Game.InternationalGamePath);
        Assert.Equal(ClientLanguage.English, settings.Game.InternationalLanguage);
        Assert.Equal(@"D:\FF14", settings.Game.GamePath!.FullName);
        Assert.Equal(@"E:\WeGame\FF14", settings.Game.WeGamePath!.FullName);
        Assert.False(settings.Game.FastLogin);
        Assert.Equal("someone", settings.Minion.Id);
        Assert.True(File.Exists(ConfigPath));
    }

    [Fact]
    public void LegacyConfigWithInternationalFields_KeepsThemAfterMigration()
    {
        File.WriteAllText(LegacyConfigPath, "{ \"InternationalGamePath\": \"D:\\\\FF14Global\", \"InternationalLanguage\": \"french\", \"MinionAttachEnabled\": true, \"MinionGroup\": \"3\" }");

        OpenStore();
        var reloaded = OpenStore();

        Assert.Equal(@"D:\FF14Global", reloaded.Settings.Game.InternationalGamePath!.FullName);
        Assert.Equal(ClientLanguage.French, reloaded.Settings.Game.InternationalLanguage);
        Assert.True(reloaded.Settings.Minion.AttachEnabled);
        Assert.Equal("3", reloaded.Settings.Minion.Group);
    }

    [Fact]
    public void InternationalFields_RoundTrip()
    {
        var store = OpenStore();
        store.Settings.Game.InternationalGamePath = new DirectoryInfo(@"D:\FINAL FANTASY XIV - A Realm Reborn");
        store.Settings.Game.InternationalLanguage = ClientLanguage.Japanese;
        store.Save();

        var reloaded = OpenStore().Settings;

        Assert.Equal(@"D:\FINAL FANTASY XIV - A Realm Reborn", reloaded.Game.InternationalGamePath!.FullName);
        Assert.Equal(ClientLanguage.Japanese, reloaded.Game.InternationalLanguage);
        Assert.Null(reloaded.Game.GamePath);
    }

    [Theory]
    [InlineData("0", ClientLanguage.Japanese)]
    [InlineData("2", ClientLanguage.German)]
    [InlineData("3", ClientLanguage.French)]
    [InlineData("4", ClientLanguage.English)]  // 4 是国服在 Dalamud 里的语言编号, 不是国际服的: 按英语
    [InlineData("-1", ClientLanguage.English)]
    [InlineData("99", ClientLanguage.English)]
    public void InternationalLanguage_UnknownNumberFallsBackToEnglish(string raw, ClientLanguage expected)
    {
        File.WriteAllText(ConfigPath, $"{{ \"Game\": {{ \"InternationalLanguage\": {raw} }} }}");

        Assert.Equal(expected, OpenStore().Settings.Game.InternationalLanguage);
    }

    /// <summary>手改配置写成名字、写错、写成 null 都不能让整份（国服也在用的）配置被判成损坏</summary>
    [Theory]
    [InlineData("\"Japanese\"", ClientLanguage.Japanese)]
    [InlineData("\"german\"", ClientLanguage.German)]
    [InlineData("\" FRENCH \"", ClientLanguage.French)]
    [InlineData("\"English\"", ClientLanguage.English)]
    [InlineData("\"0\"", ClientLanguage.Japanese)]
    [InlineData("\"3\"", ClientLanguage.French)]
    [InlineData("\"日语\"", ClientLanguage.English)]
    [InlineData("\"\"", ClientLanguage.English)]
    [InlineData("null", ClientLanguage.English)]
    [InlineData("true", ClientLanguage.English)]
    [InlineData("1.5", ClientLanguage.English)]
    [InlineData("99999999999", ClientLanguage.English)]
    [InlineData("[0]", ClientLanguage.English)]
    [InlineData("{\"x\":2}", ClientLanguage.English)]
    public void InternationalLanguage_HandEditedOddValues_NeverBreakTheSharedConfig(string raw, ClientLanguage expected)
    {
        File.WriteAllText(ConfigPath, $"{{ \"Game\": {{ \"GamePath\": \"D:\\\\FF14\", \"InternationalLanguage\": {raw} }}, \"Minion\": {{ \"Id\": \"someone\" }} }}");

        var settings = OpenStore().Settings;

        Assert.Equal(expected, settings.Game.InternationalLanguage);
        Assert.Equal(@"D:\FF14", settings.Game.GamePath!.FullName);
        Assert.Equal("someone", settings.Minion.Id);
        Assert.Empty(Directory.GetFiles(directory.FullName, "*.broken-*"));
    }

    [Fact]
    public void MinionUiFields_LoadAndStayOnDisk()
    {
        const string json = "{ \"Game\": { \"GamePath\": \"D:\\\\FF14\" }, \"Minion\": { \"AttachEnabled\": true, \"Group\": \"3\", \"AccountUid\": \"0123456789abcdef0123456789abcdef\", " +
                            "\"CardFingerprint\": \"0123456789abcdef\", \"Id\": \"fake-forum-user\", \"Password\": \"fake-forum-pass\", " +
                            "\"InstallPath\": \"D:\\\\MINI\", \"AttachDelayMS\": 8000 } }";
        File.WriteAllText(ConfigPath, json);

        var settings = OpenStore().Settings;

        Assert.True(settings.Minion.AttachEnabled);
        Assert.Equal("3", settings.Minion.Group);
        Assert.Equal("0123456789abcdef0123456789abcdef", settings.Minion.AccountUid);
        Assert.Equal("0123456789abcdef", settings.Minion.CardFingerprint);
        Assert.Equal("fake-forum-user", settings.Minion.Id);
        Assert.Equal("fake-forum-pass", settings.Minion.Password);
        Assert.Equal(@"D:\MINI", settings.Minion.InstallPath);
        Assert.Equal(8000, settings.Minion.AttachDelayMS);

        // 加载不改写配置文件
        Assert.Equal(json, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void MinionUiFields_RoundTrip()
    {
        var store = OpenStore();
        store.Settings.Minion.AttachEnabled   = true;
        store.Settings.Minion.Group           = "5";
        store.Settings.Minion.AccountUid      = "fedcba9876543210fedcba9876543210";
        store.Settings.Minion.CardFingerprint = "fedcba9876543210";
        store.Settings.Minion.Id              = "fake-forum-user";
        store.Settings.Minion.Password        = " fake pass ";
        store.Save();

        var reloaded = OpenStore().Settings;

        Assert.True(reloaded.Minion.AttachEnabled);
        Assert.Equal("5", reloaded.Minion.Group);
        Assert.Equal("fedcba9876543210fedcba9876543210", reloaded.Minion.AccountUid);
        Assert.Equal("fedcba9876543210", reloaded.Minion.CardFingerprint);
        Assert.Equal("fake-forum-user", reloaded.Minion.Id);
        Assert.Equal(" fake pass ", reloaded.Minion.Password);
    }

    [Fact]
    public void InternationalLanguage_IsWrittenAsNumber()
    {
        var store = OpenStore();
        store.Settings.Game.InternationalLanguage = ClientLanguage.French;
        store.Save();

        Assert.Contains("\"InternationalLanguage\": 3", File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void GamePathCheck_RecognizesInternationalClientLayout()
    {
        using var game = new FakeGameDirectory();
        File.WriteAllText(Path.Combine(game.Root.FullName, "game", "ffxiv_dx11.exe"), "exe");

        Assert.Equal(InternationalGamePathState.Ok, InternationalGamePath.Check(game.Root.FullName));
        Assert.Null(InternationalGamePath.Describe(InternationalGamePathState.Ok));
    }

    [Fact]
    public void GamePathCheck_RejectsMissingWrongAndChineseDirectories()
    {
        Assert.Equal(InternationalGamePathState.NotSet, InternationalGamePath.Check(null));
        Assert.Equal(InternationalGamePathState.NotSet, InternationalGamePath.Check("  "));
        Assert.Equal(InternationalGamePathState.NotFound, InternationalGamePath.Check(Path.Combine(directory.FullName, "nope")));

        // 选成了 game 那一层 / 没有可执行文件
        using var game = new FakeGameDirectory();
        Assert.Equal(InternationalGamePathState.NotGameRoot, InternationalGamePath.Check(game.Root.FullName));
        File.WriteAllText(Path.Combine(game.Root.FullName, "game", "ffxiv_dx11.exe"), "exe");
        Assert.Equal(InternationalGamePathState.NotGameRoot, InternationalGamePath.Check(Path.Combine(game.Root.FullName, "game")));

        // 国服客户端: 盛趣有 sdo, WeGame 有 rail_files
        Directory.CreateDirectory(Path.Combine(game.Root.FullName, "sdo"));
        Assert.Equal(InternationalGamePathState.LooksLikeChineseClient, InternationalGamePath.Check(game.Root.FullName));
        Directory.Delete(Path.Combine(game.Root.FullName, "sdo"));
        Directory.CreateDirectory(Path.Combine(game.Root.FullName, "rail_files"));
        Assert.Equal(InternationalGamePathState.LooksLikeChineseClient, InternationalGamePath.Check(game.Root.FullName));

        foreach (var state in Enum.GetValues<InternationalGamePathState>().Where(x => x != InternationalGamePathState.Ok))
            Assert.False(string.IsNullOrWhiteSpace(InternationalGamePath.Describe(state)));
    }
}
