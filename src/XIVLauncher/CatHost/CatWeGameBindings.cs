using System.IO;
using Serilog;

namespace XIVLauncher.CatHost;

/// <summary>
///     账号库里的 WeGame 号（WeGame 用户号）属于 Cat 的哪条客户游戏账号。客户游戏账号的编号改账号不变,
///     所以按它认 WeGame 号, 不受任务里填的 QQ 号写错、改过的影响
/// </summary>
public interface ICatWeGameBindings
{
    /// <summary>这个 WeGame 用户号记着的客户游戏账号; 没记过为 null</summary>
    string? AccountOf(string userId);

    /// <summary>记着这个客户游戏账号的 WeGame 用户号; 没有为 null</summary>
    string? UserOf(string catAccountId);

    /// <summary>把这个 WeGame 用户号记到这个客户游戏账号下; 这个客户游戏账号原来记着的别的 WeGame 用户号一并去掉</summary>
    void Bind(string userId, string catAccountId);
}

/// <summary>
///     存在启动器数据目录下, 每个 WeGame 用户号一个文件（文件名是用户号, 内容是客户游戏账号编号）:
///     多个无界面进程同时写不同的号互不覆盖, 写同一个号时后写的为准。上游的账号库结构不动
/// </summary>
public sealed class CatWeGameBindings(string directory) : ICatWeGameBindings
{
    private const string FILE_EXTENSION = ".txt";

    /// <summary>默认目录: 启动器数据目录下的 cat-wegame-bindings</summary>
    public static CatWeGameBindings ForRoaming(string roamingPath) =>
        new(Path.Combine(roamingPath, "cat-wegame-bindings"));

    /// <inheritdoc />
    public string? AccountOf(string userId)
    {
        if (!IsUserId(userId))
            return null;

        try
        {
            var path = PathOf(userId);
            return File.Exists(path) ? Normalize(File.ReadAllText(path)) : null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[CatHost] 读 WeGame 号与客户游戏账号的对应失败: {UserId}", userId);
            return null;
        }
    }

    /// <inheritdoc />
    public string? UserOf(string catAccountId)
    {
        var wanted = Normalize(catAccountId);

        if (wanted == null || !Directory.Exists(directory))
            return null;

        try
        {
            return Directory.EnumerateFiles(directory, $"*{FILE_EXTENSION}")
                            .Select(path => (User: Path.GetFileNameWithoutExtension(path), Path: path, Time: File.GetLastWriteTimeUtc(path)))
                            .Where(x => IsUserId(x.User) && string.Equals(Normalize(File.ReadAllText(x.Path)), wanted, StringComparison.Ordinal))
                            .OrderByDescending(x => x.Time)
                            .Select(x => x.User)
                            .FirstOrDefault();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[CatHost] 按客户游戏账号找 WeGame 号失败: {Account}", wanted);
            return null;
        }
    }

    /// <inheritdoc />
    public void Bind(string userId, string catAccountId)
    {
        var account = Normalize(catAccountId);

        if (!IsUserId(userId) || account == null)
            return;

        try
        {
            Directory.CreateDirectory(directory);

            var path = PathOf(userId);
            var tmp  = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, account);
            File.Move(tmp, path, true);

            // 同一个客户游戏账号只对着一个 WeGame 号: 客户换了号, 旧号不再算他的
            foreach (var other in Directory.EnumerateFiles(directory, $"*{FILE_EXTENSION}"))
            {
                var otherUser = Path.GetFileNameWithoutExtension(other);

                if (!string.Equals(otherUser, userId, StringComparison.Ordinal) && string.Equals(Normalize(File.ReadAllText(other)), account, StringComparison.Ordinal))
                    File.Delete(other);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[CatHost] 记 WeGame 号与客户游戏账号的对应失败: {UserId} → {Account}", userId, account);
        }
    }

    private string PathOf(string userId) =>
        Path.Combine(directory, userId + FILE_EXTENSION);

    /// <summary>WeGame 用户号全是数字（也挡住拿它拼出别的路径）</summary>
    private static bool IsUserId(string? userId) =>
        userId is { Length: > 0 and <= 64 } && userId.All(char.IsAsciiDigit);

    /// <summary>客户游戏账号编号统一成小写带连字符的写法; 不是编号返回 null</summary>
    internal static string? Normalize(string? catAccountId) =>
        Guid.TryParse(catAccountId?.Trim(), out var id) && id != Guid.Empty ? id.ToString("D") : null;
}
