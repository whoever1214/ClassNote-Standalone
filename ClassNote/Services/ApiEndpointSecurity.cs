using System;
using System.Net;
using System.Net.Sockets;

namespace ClassNote.Services;

/// <summary>
/// API 基础地址的格式校验。
///
/// 策略（v1.2.1 起，按用户要求允许**明文 http**）：
/// · https 与 http **都放行**——用户可能连的是内网自建模型服务（http://192.168.x.x:端口），
///   强行禁止会让这类环境根本用不了；
/// · 仍然拒绝：不是合法绝对 URL（缺协议等）、协议不是 http/https、地址里内嵌 user:password@
///   （鉴权信息应该填在「LLM API Key」输入框里，写进 URL 会被日志/代理原样记录）。
///
/// 明文 http 的风险没有消失：请求头里的 <c>Authorization: Bearer &lt;API Key&gt;</c> 会以
/// 明文经过路由器与链路上的每一跳。因此界面会给出**非阻塞**提示（见 <see cref="IsPlainHttp"/>），
/// 但不再阻止保存与发请求。
/// </summary>
public static class ApiEndpointSecurity
{
    /// <summary>
    /// 校验基础地址格式。返回 <c>null</c> 表示可用；否则返回面向用户的拒绝原因。
    /// 空字符串视为"使用默认地址"（https），放行。
    /// </summary>
    public static string? Validate(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return null;

        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
            return "API 基础地址不是合法的网址：请填完整地址（含 https:// 或 http://），例如 https://api.deepseek.com。";

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return "API 基础地址里不要包含用户名密码：请删掉地址中的 user:password@ 部分，Key 已由下面的输入框单独配置。";

        if (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            return null;

        return $"不支持 {uri.Scheme}:// 协议：请改用 https:// 或 http:// 地址。";
    }

    /// <summary>地址是否格式合法（便于调用方写"能连就测"的短路判断）。</summary>
    public static bool IsSafe(string? baseUrl) => Validate(baseUrl) == null;

    /// <summary>
    /// 地址是"明文 http 且不是本机回环"：Key 会在网络上明文传输。
    /// 只用于界面提示（不阻止保存/发请求——用户已明确要求支持明文 http）。
    /// </summary>
    public static bool IsPlainHttp(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return false;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
            return false;
        return uri.Scheme == Uri.UriSchemeHttp && !IsLoopback(uri.Host);
    }

    /// <summary>主机名是否指向本机回环（localhost / 127.x / ::1）。</summary>
    public static bool IsLoopback(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        // IPv6 字面量在 Uri.Host 里带方括号（[::1]），去掉后再判断
        var bare = host.Trim('[', ']');
        if (!IPAddress.TryParse(bare, out var ip))
            return false;
        if (IPAddress.IsLoopback(ip))
            return true;
        return ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4());
    }
}
