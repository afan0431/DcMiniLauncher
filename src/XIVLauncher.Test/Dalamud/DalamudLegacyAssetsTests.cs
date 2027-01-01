using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using XIVLauncher.Dalamud;

namespace XIVLauncher.Test.Dalamud;

/// <summary>发行源清单删掉、插件还在用的字体由启动器补上</summary>
public sealed class DalamudLegacyAssetsTests : IDisposable
{
    private const string KR  = "UIRes/NotoSansKR-Regular.otf";
    private const string CJK = "UIRes/NotoSansCJK-Regular.ttc";

    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("dml-legacy-assets-");

    public void Dispose()
    {
        try
        {
            root.Delete(true);
        }
        catch
        {
            // 临时目录, 删不掉不影响结果
        }
    }

    private string Write(int version, string name, string text)
    {
        var path = Path.Combine(root.FullName, version.ToString(), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string Read(int version, string name) =>
        File.ReadAllText(Path.Combine(root.FullName, version.ToString(), name));

    private async Task EnsureAssetsAsync(int version)
    {
        var hash     = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("cjk")));
        var manifest = JsonSerializer.Serialize(new { Version = version, Assets = new[] { new { FileName = CJK, Hash = hash, Size = 3 } } });
        var client   = new HttpClient(new ManifestHandler(manifest));
        var updater  = new DalamudUpdater(root, root, root, root, client);

        await DalamudAssetManager.EnsureAssets(updater, root, client);
    }

    [Fact]
    public async Task OldVersionPresent_OriginalIsCarriedOver()
    {
        Write(6, KR, "kr");
        Write(8, CJK, "cjk");
        File.WriteAllText(Path.Combine(root.FullName, "asset.ver"), "6");

        await EnsureAssetsAsync(8);

        Assert.Equal("kr", Read(8, KR));
    }

    /// <summary>已经升到新版本、旧目录也清掉了的机器: 走「校验通过, 跳过更新」那条路也要补</summary>
    [Fact]
    public async Task AlreadyUpToDate_NoOldVersion_SubstituteIsUsed()
    {
        Write(8, CJK, "cjk");
        File.WriteAllText(Path.Combine(root.FullName, "asset.ver"), "8");

        await EnsureAssetsAsync(8);

        Assert.Equal("cjk", Read(8, KR));
        Assert.False(File.Exists(Path.Combine(root.FullName, "8", "UIRes/gamesym.ttf")));
    }

    /// <summary>再走一次完整更新时, 补的字体不当多余文件删掉, 别的多余文件照删</summary>
    [Fact]
    public async Task FullUpdate_KeepsCarriedFont_RemovesOtherExtras()
    {
        Write(8, CJK, "cjk");
        Write(8, KR, "kr");
        var extra = Write(8, "UIRes/extra.bin", "x");

        await EnsureAssetsAsync(8);

        Assert.Equal("kr", Read(8, KR));
        Assert.False(File.Exists(extra));
    }

    private sealed class ManifestHandler(string manifest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) });
    }
}
