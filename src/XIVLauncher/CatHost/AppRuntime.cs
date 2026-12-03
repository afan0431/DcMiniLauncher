using XIVLauncher.Application.Diagnostics;
using XIVLauncher.CatHost;
using XIVLauncher.Core;
using XIVLauncher.Dalamud;
using XIVLauncher.Settings;

namespace XIVLauncher;

/// <summary>
///     本进程的路径、设置、账号库与 Dalamud 服务。界面版在依赖容器装好后填, 无界面进程在自己的初始化里填;
///     上号、守护、挂 Minion 这些两边共用的代码从这里取, 不各自再建一套
/// </summary>
internal static class AppRuntime
{
    private static AppPaths? paths;

    /// <summary>数据目录等路径; 进程启动早期（解析完命令行）就有</summary>
    public static AppPaths Paths
    {
        get => paths ?? throw new InvalidOperationException("路径尚未初始化");
        set => paths = value;
    }

    /// <summary>路径是否已经有了</summary>
    public static bool HasPaths => paths != null;

    /// <summary>设置的存取; 还没加载时为 null</summary>
    public static ISettingsStore? SettingsStore { get; set; }

    /// <summary>当前设置; 还没加载时为 null</summary>
    public static LauncherSettings? Settings => SettingsStore?.Settings;

    /// <summary>账号库; 还没加载时为 null</summary>
    public static CatAccounts? Accounts { get; set; }

    /// <summary>Dalamud 服务; 还没建时为 null</summary>
    public static IDalamudService? Dalamud { get; set; }

    /// <summary>排障信息服务; 还没建时为 null</summary>
    public static IDiagnosticsService? Diagnostics { get; set; }
}
