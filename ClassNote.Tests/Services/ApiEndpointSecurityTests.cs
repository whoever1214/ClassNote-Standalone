using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// API 地址校验（v1.2.1 起允许明文 http）：
/// · 格式合法（http/https）就放行——内网自建模型服务常见 http://192.168.x.x:端口；
/// · 缺协议 / 非 http(s) / 地址里带 user:password@ 仍然拒绝；
/// · 明文 http（非回环）只给**非阻塞提示**（<see cref="ApiEndpointSecurity.IsPlainHttp"/>），不阻止使用。
/// </summary>
public class ApiEndpointSecurityTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://api.deepseek.com")]
    [InlineData("https://api.deepseek.com/v1")]
    [InlineData("http://127.0.0.1:11434")]
    [InlineData("http://localhost:8000/v1")]
    [InlineData("http://[::1]:8080")]
    [InlineData("https://192.168.1.10:8443")]
    public void Validate_AllowsSafeEndpoints(string? url)
    {
        Assert.Null(ApiEndpointSecurity.Validate(url));
        Assert.True(ApiEndpointSecurity.IsSafe(url));
    }

    [Theory]
    [InlineData("http://api.deepseek.com")]
    [InlineData("http://192.168.1.10:8000")]
    [InlineData("http://10.0.0.5")]
    public void Validate_AllowsPlainHttpToNetwork(string url)
    {
        // v1.2.1：用户明确要求支持明文 http（内网自建服务）——不再拒绝，只在界面上给提示
        Assert.Null(ApiEndpointSecurity.Validate(url));
        Assert.True(ApiEndpointSecurity.IsSafe(url));
    }

    [Theory]
    [InlineData("http://api.deepseek.com")]
    [InlineData("http://192.168.1.10:8000")]
    [InlineData("http://10.0.0.5")]
    public void IsPlainHttp_FlagsNonLoopbackHttp(string url)
    {
        Assert.True(ApiEndpointSecurity.IsPlainHttp(url));
    }

    [Theory]
    [InlineData("https://api.deepseek.com")]
    [InlineData("https://192.168.1.10:8443")]
    [InlineData("http://127.0.0.1:11434")]
    [InlineData("http://localhost:8000/v1")]
    [InlineData("http://[::1]:8080")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("不是网址")]
    public void IsPlainHttp_FalseForHttpsLoopbackAndGarbage(string? url)
    {
        Assert.False(ApiEndpointSecurity.IsPlainHttp(url));
    }

    [Fact]
    public void Validate_RejectsMissingScheme()
    {
        Assert.NotNull(ApiEndpointSecurity.Validate("api.deepseek.com"));
    }

    [Fact]
    public void Validate_RejectsUnsupportedScheme()
    {
        Assert.NotNull(ApiEndpointSecurity.Validate("ftp://example.com"));
    }

    [Fact]
    public void Validate_RejectsEmbeddedCredentials()
    {
        // 地址里带 user:password@ 说明用户把鉴权信息填错了位置
        Assert.NotNull(ApiEndpointSecurity.Validate("https://user:secret@api.deepseek.com"));
        Assert.NotNull(ApiEndpointSecurity.Validate("http://user:secret@192.168.1.10:8000"));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("127.5.6.7", true)]
    [InlineData("[::1]", true)]
    [InlineData("192.168.1.1", false)]
    [InlineData("api.deepseek.com", false)]
    [InlineData("", false)]
    public void IsLoopback_ClassifiesHosts(string host, bool expected)
    {
        Assert.Equal(expected, ApiEndpointSecurity.IsLoopback(host));
    }
}
