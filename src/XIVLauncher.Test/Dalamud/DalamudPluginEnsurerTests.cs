using Newtonsoft.Json.Linq;
using Xunit;
using XIVLauncher.Dalamud;

namespace XIVLauncher.Test.Dalamud;

/// <summary>起游戏前改 dalamudConfig.json: 卫月 27-01-01-01 起的新格式与之前的旧格式各按各的写</summary>
public sealed class DalamudPluginEnsurerTests
{
    private const string NAME    = "Afan";
    private const string REPO    = "https://example.test/repo.json";
    private const string ID      = "b001f453-97bc-4c5e-bc4f-35f0184caa92";
    private const string DEFAULT = "00000000-0000-0000-0000-000000000001";
    private const string BOUND   = "11111111-1111-1111-1111-111111111111";
    private const string OTHER   = "22222222-2222-2222-2222-222222222222";

    private static bool HasLegacyMarks(JObject config) =>
        config.Descendants().OfType<JProperty>().Any(x => x.Name is "$type" or "$values");

    private static JObject Profile(JObject config, string id) =>
        config["PluginProfiles"]!.OfType<JObject>().Single(x => (string?)x["id"] == id);

    [Fact]
    public void NewFormat_AddsRepoAndEnables_WithoutLegacyMarks()
    {
        var config = JObject.Parse
        (
            $$"""
              { "ThirdRepoList": null, "DefaultFontSpec": { "$fontSpec": "x" }, "RepoList": [ { "Url": "https://a.test", "Name": null, "IsEnabled": true } ],
                "ActiveProfileGUID": "{{DEFAULT}}", "CharacterProfileBindings": [], "DevPluginLoadLocations": [],
                "PluginProfiles": [ { "id": "{{DEFAULT}}", "n": "默认", "p": [ { "n": "{{NAME}}", "id": "{{ID}}", "e": false } ] } ] }
              """
        );

        Assert.False(DalamudPluginEnsurer.HasEnabledDevPlugin(config, NAME));
        Assert.Equal((true, true), DalamudPluginEnsurer.ApplyToConfig(config, NAME, REPO, ID));

        Assert.Equal(REPO, (string?)config["RepoList"]![1]!["Url"]);
        Assert.True((bool)config["RepoList"]![1]!["IsEnabled"]!);
        Assert.True((bool)Profile(config, DEFAULT)["p"]!.Single()["e"]!);
        Assert.False(HasLegacyMarks(config));

        // 已经对了就不再写文件
        Assert.Equal((false, false), DalamudPluginEnsurer.ApplyToConfig(config, NAME, REPO, ID));
    }

    /// <summary>登录角色会换到绑定的合集, 那个合集里也要有; 没在用的合集不动</summary>
    [Fact]
    public void NewFormat_EnablesInBoundProfile_LeavesUnusedAlone()
    {
        var config = JObject.Parse
        (
            $$"""
              { "RepoList": [], "CharacterProfileBindings": [ { "c": 1, "g": "{{BOUND}}" } ],
                "PluginProfiles": [ { "id": "{{BOUND}}", "n": "a", "p": [] }, { "id": "{{OTHER}}", "n": "b", "p": [ { "n": "{{NAME}}", "id": "{{ID}}", "e": false } ] } ] }
              """
        );

        DalamudPluginEnsurer.ApplyToConfig(config, NAME, REPO, ID);

        Assert.True((bool)Profile(config, DEFAULT)["p"]!.Single()["e"]!);
        Assert.True((bool)Profile(config, BOUND)["p"]!.Single()["e"]!);
        Assert.False((bool)Profile(config, OTHER)["p"]!.Single()["e"]!);
        Assert.False(HasLegacyMarks(config));
    }

    [Theory]
    [InlineData("""{ "DevPluginLoadLocations": [ { "Path": "D:\\x\\Afan.dll", "IsEnabled": true } ] }""")]
    [InlineData("""{ "DevPluginLoadLocations": { "$type": "t", "$values": [ { "$type": "t", "Path": "D:\\x\\Afan.dll", "IsEnabled": true } ] } }""")]
    public void DevPlugin_IsRecognizedInBothFormats(string json) =>
        Assert.True(DalamudPluginEnsurer.HasEnabledDevPlugin(JObject.Parse(json), NAME));

    /// <summary>还没跑过新版卫月的机器: 照旧按旧格式写, 由卫月自己迁移</summary>
    [Fact]
    public void LegacyFormat_StaysLegacy()
    {
        var config = JObject.Parse
        (
            $$"""
              { "$type": "Dalamud.Configuration.Internal.DalamudConfiguration, Dalamud", "ThirdRepoList": { "$type": "t", "$values": [] },
                "DefaultProfile": { "$type": "t", "Plugins": { "$type": "t", "$values": [ { "$type": "t", "InternalName": "{{NAME}}", "WorkingPluginId": "{{ID}}", "IsEnabled": false } ] } },
                "SavedProfiles": { "$type": "t", "$values": [] } }
              """
        );

        Assert.Equal((true, true), DalamudPluginEnsurer.ApplyToConfig(config, NAME, REPO, ID));

        Assert.Equal(REPO, (string?)config["ThirdRepoList"]!["$values"]!.Single()["Url"]);
        Assert.True((bool)config["DefaultProfile"]!["Plugins"]!["$values"]!.Single()["IsEnabled"]!);
        Assert.Null(config["RepoList"]);
        Assert.Null(config["PluginProfiles"]);
    }
}
