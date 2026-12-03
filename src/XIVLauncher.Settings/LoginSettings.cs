using XIVLauncher.Login.Models;

namespace XIVLauncher.Settings;

public sealed class LoginSettings
{
    /// <summary>选中的登录方式</summary>
    public LoginType SelectedLoginType { get; set; } = LoginType.Slide;

    /// <summary>打开启动器时是否自动登录上次的账号。每次登录盛趣都会换发凭证, 号可能正在别的电脑上挂着, 所以默认不开</summary>
    public bool AutoLoginToLastAccount { get; set; }

    /// <summary>新登录是否需要设备档案设置</summary>
    public bool RequireDeviceProfileSetupForNewLogin { get; set; }

    /// <summary>扫码登录前是否需要指定设备信息</summary>
    public bool RequireDeviceProfileSetupForQRCodeLogin { get; set; }
}
