using System;
using System.Net;
using System.Net.Sockets;

namespace ClassNote.Services;

/// <summary>
/// API 基础地址的安全校验：**不允许把 API Key 明文发到网络上**。
///
/// 背景：设置页允许用户随意填「API 基础地址」（默认 https://api.deepseek.com，也支持自建服务）。
/// 如果填的是 <c>http://</c> 且指向非本机地址，那么每个请求里的
/// <c>Authorization: Bearer &lt;API Key&gt;</c> 都会以明文经过路由器和链路上的每一跳——
/// 同一间教室/同一个网络里的任何人都能抓到用户自己的付费密钥。
///
/// 策略：
/// · https 一律放行（含自签证书的自建服务，用户自己承担）；
/// · http 只放行**本机回环**（127.0.0.0/8、::1、localhost）——本机自建 Ollama / llama.cpp
///   的常见配置，流量不出网卡，没有泄露风险；
/// · 其余 http（含内网 IP、域名）一律拒绝，并给出可操作的改法。
/// </summary>
public static class ApiEndpointSecurity
{
    /// <summary>
    /// 校验基础地址。返回 <c>null</c> 表示可以安全使用；否则返回面向用户的拒绝原因。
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

        if (uri.Scheme == Uri.UriSchemeHttps)
            return null;

        if (uri.Scheme != Uri.UriSchemeHttp)
            return $"不支持 {uri.Scheme}:// 协议：请改用 https:// 地址（或本机 http://127.0.0.1:端口）。";

        if (IsLoopback(uri.Host))
            return null;

        return $"拒绝使用明文 http 地址「{baseUrl.Trim()}」：这样 API Key 会以明文在网络上传输，" +
               "同一网络中的任何人都可能截获并使用它。请把地址改成 https://；" +
               "如果是本机自建模型服务，请用 http://127.0.0.1:端口 或 http://localhost:端口。";
    }

    /// <summary>地址是否本就是安全的（便于调用方写"能连就测"的短路判断）。</summary>
    public static bool IsSafe(string? baseUrl) => Validate(baseUrl) == null;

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
