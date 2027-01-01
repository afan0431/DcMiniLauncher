using Serilog;

namespace XIVLauncher.Dalamud;

/// <summary>
///     资源版本 8 起发行源的清单里没有、但插件还按文件名去读的字体。缺了它们, 插件抛出的异常会让整个游戏崩溃
///     （2027-01-01: Umbra 读 NotoSansKR-Regular.otf）。发行源上旧文件已经下载不到, 所以先从本机旧版本目录搬原文件,
///     没有就用清单里同一系列的字体顶上
/// </summary>
internal static class DalamudLegacyAssets
{
    /// <summary>旧文件名 → 顶替它的文件名（都相对资源目录）; null = 没有能顶替的, 只搬原文件</summary>
    private static readonly IReadOnlyDictionary<string, string?> Fonts = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["UIRes/NotoSansKR-Regular.otf"]    = "UIRes/NotoSansCJK-Regular.ttc",
        ["UIRes/NotoSansCJKjp-Medium.otf"]  = "UIRes/NotoSansCJK-Medium.ttc",
        ["UIRes/FontAwesomeFreeSolid.otf"]  = "UIRes/FontAwesome710FreeSolid.otf",
        ["UIRes/gamesym.ttf"]               = null,
        ["UIRes/LodestoneGameSymbol.ttf"]   = null
    };

    /// <summary>是不是这里补的文件（清理「清单外的多余文件」时要留下）</summary>
    public static bool Contains(string relativePath) =>
        Fonts.ContainsKey(relativePath);

    /// <summary>
    ///     补齐 <paramref name="currentDir" /> 里缺的旧字体; 已有的不动。要在清理旧版本目录之前调用。失败只记日志, 不影响起游戏
    /// </summary>
    public static void Ensure(DirectoryInfo baseDir, DirectoryInfo currentDir)
    {
        foreach (var (name, substitute) in Fonts)
        {
            var target = Path.Combine(currentDir.FullName, name);

            if (File.Exists(target))
                continue;

            try
            {
                var source = FindOriginal(baseDir, currentDir, name) ?? (substitute == null ? null : Path.Combine(currentDir.FullName, substitute));

                if (source == null || !File.Exists(source))
                    continue;

                // 先写临时文件再改名: 中途断掉不会留下半个字体
                var temp = $"{target}.{Environment.ProcessId}.tmp";
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                try
                {
                    File.Copy(source, temp, true);
                    File.Move(temp, target, true);
                }
                finally
                {
                    File.Delete(temp);
                }

                Log.Information("[DASSET] 补上清单里没有、插件还在用的字体 {Name}（来自 {Source}）", name, Path.GetRelativePath(baseDir.FullName, source));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[DASSET] 补字体 {Name} 失败", name);
            }
        }
    }

    /// <summary>本机别的资源版本目录里的原文件, 版本新的优先</summary>
    private static string? FindOriginal(DirectoryInfo baseDir, DirectoryInfo currentDir, string name) =>
        baseDir.EnumerateDirectories()
               .Where(x => x.Name != currentDir.Name && int.TryParse(x.Name, out _))
               .OrderByDescending(x => int.Parse(x.Name))
               .Select(x => Path.Combine(x.FullName, name))
               .FirstOrDefault(File.Exists);
}
