using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// API 地址安全校验：**API Key 只能发给 https 或本机回环地址**。
/// 这是 v1.2 修掉的密钥外泄路径之一（明文 http 会把 Bearer Key 暴露给同网络任何人）。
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
    public void Validate_RejectsPlainHttpToNetwork(string url)
    {
        var reason = ApiEndpointSecurity.Validate(url);

        Assert.NotNull(reason);
        Assert.Contains("明文", reason);
        Assert.False(ApiEndpointSecurity.IsSafe(url));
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
