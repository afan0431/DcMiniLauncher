using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Serilog;
using XIVLauncher.Login.Models;
using XIVLauncher.Minion;

namespace XIVLauncher.InGame;

/// <summary>
///     登记本启动器守着的游戏客户端, 并按进程号落本机接口的端口文件。多开时各是各的。
/// </summary>
public static class RunningGameRegistry
{
    public sealed record Entry(Process Process, InGameAgents Agents);

    private static readonly ConcurrentDictionary<int, Entry> ENTRIES = new();

    /// <summary>
    ///     本进程当前的本机接口端口; 0 = 没在监听
    /// </summary>
    public static int CurrentLocalApiPort { get; set; }

    /// <summary>
    ///     游戏内的 Afan 要知道往哪个端口发请求（取任务单、报进度）: 按 PID 落一个小文件,
    ///     Lua 用 <c>io.open</c> 就能读到。文件名沿用早先的 <c>dctravel-</c> 前缀, 游戏内那侧按这个名字找。
    ///     <para>
    ///         为什么放 ProgramData 而不是 <c>%TEMP%</c>: Minion 的 Lua 沙箱没有 <c>os.getenv</c>,
    ///         读不到任何环境变量, 所以两边只能约定一个不依赖环境变量的固定路径。
    ///     </para>
    /// </summary>
    public static string PortFilePath(int processId) =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DcMiniLauncher",
            $"dctravel-{processId}.port");

    public static void Register(Process process, InGameAgents agents, int localApiPort = 0)
    {
        ENTRIES[process.Id] = new Entry(process, agents);
        Log.Debug("[RunningGame] 登记 PID={Pid} agents={Agents}", process.Id, agents);

        WritePortFile(process.Id, localApiPort > 0 ? localApiPort : CurrentLocalApiPort);
    }

    private static void WritePortFile(int processId, int localApiPort)
    {
        if (localApiPort <= 0)
            return;

        try
        {
            var portFile = PortFilePath(processId);
            Directory.CreateDirectory(Path.GetDirectoryName(portFile)!);
            File.WriteAllText(portFile, localApiPort.ToString());
            Log.Debug("[RunningGame] 端口文件已写: {Path} = {Port}", portFile, localApiPort);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[RunningGame] 写端口文件失败, 游戏内将找不到本机接口");
        }
    }

    public static void Unregister(int processId)
    {
        if (ENTRIES.TryRemove(processId, out _))
            Log.Debug("[RunningGame] 注销 PID={Pid}", processId);

        MinionOccupancy.Delete(processId);
        MiniModuleInjector.DeleteModeFile(processId);

        try
        {
            var path = PortFilePath(processId);

            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[RunningGame] 删端口文件失败 PID={Pid}", processId);
        }
    }

    /// <summary>
    ///     清掉「进程已经不在了」的端口文件。
    ///     <para>
    ///         启动器被强杀时 <see cref="Unregister" /> 跑不到, 文件就留在盘上。
    ///         游戏内那侧照样能读到它, 于是一直往一个没人听的端口打 —— 日志刷屏、
    ///         界面还显示可用。所以每轮启动先扫一遍。
    ///     </para>
    ///     ⚠ 只按「PID 对应的进程还在不在」判断, 不判断它是不是游戏 ——
    ///     PID 会被系统回收复用, 但复用者不会去读这个文件, 留着最多是个无害的垃圾;
    ///     而误删一个活着的客户端的端口文件, 会让那个客户端的游戏内 UI 直接失联。
    /// </summary>
    public static void PruneStalePortFiles()
    {
        MinionOccupancy.PruneStale();

        string[] files;

        try
        {
            var directory = Path.GetDirectoryName(PortFilePath(0))!;

            if (!Directory.Exists(directory))
                return;

            files = Directory.GetFiles(directory, "dctravel-*.port");
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[RunningGame] 枚举端口文件失败");
            return;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);

            if (!int.TryParse(name.AsSpan("dctravel-".Length), out var pid))
                continue;

            try
            {
                using (Process.GetProcessById(pid))
                    continue;   // 进程还在, 留着
            }
            catch (ArgumentException)
            {
                // 进程没了 —— 往下删
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[RunningGame] 检查 PID={Pid} 失败, 保留端口文件", pid);
                continue;
            }

            try
            {
                File.Delete(file);
                Log.Debug("[RunningGame] 清掉残留端口文件: {Path}（PID={Pid} 已退出）", file, pid);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[RunningGame] 删残留端口文件失败: {Path}", file);
            }
        }
    }
}
