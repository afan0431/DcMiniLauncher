using System.Net;
using System.Net.Sockets;

namespace XIVLauncher.CatHost;

/// <summary>
///     本机接口用的端口
/// </summary>
internal static class CatPorts
{
    /// <summary>
    ///     向系统要一个当前空闲的本机端口; 返回后可能被别人占走, 调用方监听失败要重试
    /// </summary>
    public static int GetAvailable()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
