using System.IO;
using XIVLauncher.Dalamud;
using Xunit;

namespace XIVLauncher.Test.Dalamud;

/// <summary>
///     补装插件: 版本目录只剩同机在跑的游戏占着的文件时, 也要把其余文件补齐
/// </summary>
public sealed class DalamudPluginEnsurerTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"dml-ensure-{Guid.NewGuid():N}"));

    public void Dispose() => root.Delete(true);

    private DirectoryInfo Make(string name, params (string Path, string Text)[] files)
    {
        var dir = root.CreateSubdirectory(name);

        foreach (var (path, text) in files)
        {
            var file = new FileInfo(Path.Combine(dir.FullName, path));
            file.Directory!.Create();
            File.WriteAllText(file.FullName, text);
        }

        return dir;
    }

    private static string Read(DirectoryInfo dir, string path) => File.ReadAllText(Path.Combine(dir.FullName, path));

    [Fact]
    public void LockedLeftoverWithSameContent_IsKept_AndTheRestIsFilledIn()
    {
        var source = Make("new", ("Afan.dll", "dll"), ("Afan.json", "manifest"), (@"tools\raphael-cli.exe", "cli"));
        var target = Make("0.1.717.0", (@"tools\raphael-cli.exe", "cli"));

        using (new FileStream(Path.Combine(target.FullName, @"tools\raphael-cli.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            DalamudPluginEnsurer.FillVersionDirectory(source, target, "Afan.json");

        Assert.Equal("dll", Read(target, "Afan.dll"));
        Assert.Equal("manifest", Read(target, "Afan.json"));
        Assert.Equal("cli", Read(target, @"tools\raphael-cli.exe"));
    }

    [Fact]
    public void LockedFileWithOtherContent_Fails_WithoutWritingTheManifest()
    {
        var source = Make("new", ("Afan.json", "manifest"), ("Zlast.dll", "new"));
        var target = Make("0.1.717.0", ("Zlast.dll", "old"));

        using (new FileStream(Path.Combine(target.FullName, "Zlast.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => DalamudPluginEnsurer.FillVersionDirectory(source, target, "Afan.json"));

        Assert.False(File.Exists(Path.Combine(target.FullName, "Afan.json")));
    }
}
