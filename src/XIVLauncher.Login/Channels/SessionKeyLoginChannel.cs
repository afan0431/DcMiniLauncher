using Serilog;
using XIVLauncher.Login.Client;
using XIVLauncher.Login.Exceptions;
using XIVLauncher.Login.Models;

namespace XIVLauncher.Login.Channels;

public sealed class SessionKeyLoginChannel
(
    LoginChannelContext context
) : ILoginChannel
{
    public LoginType Type => LoginType.QuickLogin;

    public async Task<LoginResult> LoginAsync
    (
        LoginRequest      request,
        CancellationToken cancellationToken = default
    )
    {
        var guid = await context.GetGUIDAsync(cancellationToken).ConfigureAwait(false);
        var (autoLoginSndaID, tgt, newAutoLoginSessionKey) = await context.UpdateAutoLoginSessionKeyAsync(guid, request.Secret, cancellationToken).ConfigureAwait(false);

        var result = await context.GetJSONAsync("fastLogin.json", [$"tgt={tgt}", $"guid={guid}"], cancellationToken: cancellationToken).ConfigureAwait(false);

        string sndaID;

        if (result.ReturnCode == (int)LoginExceptionCode.FastLoginUnsupportedAccountType && !string.IsNullOrEmpty(autoLoginSndaID) && !string.IsNullOrEmpty(tgt))
        {
            // fastLogin 不收这类账号, 但 autoLogin 已登录成功: 直接用 autoLogin 的 TGT, 与扫码登录一样由 ssoLogin 换游戏票据
            Log.Warning("[SessionKeyLoginChannel] fastLogin.json 不支持此类型账号 ({ReturnCode}), 改用 autoLogin 返回的登录状态", result.ReturnCode);
            sndaID = autoLoginSndaID;
        }
        else
        {
            if (result.ReturnCode != 0)
                throw new LoginException(result.ReturnCode, result.Data.FailReason, true);

            sndaID = result.Data.SndaID;
            tgt    = result.Data.Tgt;
        }

        try
        {
            return LoginChannelContext.BuildOkLoginResult
                (request.Account, sndaID, null, newAutoLoginSessionKey, LoginType.QuickLogin, tgt, guid, request.DeviceProfile);
        }
        catch (Exception ex)
        {
            if (ex is LoginException loginException)
                loginException.RemoveQuickLoginSecret = true;

            throw;
        }
    }
}
