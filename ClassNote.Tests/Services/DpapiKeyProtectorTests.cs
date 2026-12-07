using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// API Key 落盘保护：
/// · 新格式（<c>dpapi2:</c>）带应用专属熵，同用户下的其它进程解不开；
/// · 旧格式（<c>dpapi:</c>）仍能解密，且会被识别出来以便启动时原地升级；
/// · 指纹是"Key 是否变过"的比较依据，界面缓存不再长期持有明文 Key。
/// </summary>
public class DpapiKeyProtectorTests
{
    [Fact]
    public void Protect_ThenUnprotect_RoundTrips()
    {
        const string key = "sk-test-1234567890abcdef";

        var stored = DpapiKeyProtector.Protect(key);

        Assert.StartsWith("dpapi2:", stored);
        Assert.DoesNotContain(key, stored);                 // 磁盘上不是明文
        Assert.Equal(key, DpapiKeyProtector.Unprotect(stored));
    }

    [Fact]
    public void Protect_Empty_ReturnsEmpty()
    {
        Assert.Equal("", DpapiKeyProtector.Protect(""));
        Assert.Equal("", DpapiKeyProtector.Unprotect(""));
    }

    [Fact]
    public void Protect_IsIdempotentForAlreadyEncryptedValue()
    {
        var stored = DpapiKeyProtector.Protect("sk-test");

        Assert.Equal(stored, DpapiKeyProtector.Protect(stored));
    }

    [Fact]
    public void Unprotect_LegacyPlaintext_IsPassedThrough()
    {
        // 更早的版本曾明文落盘：必须还能读出来，否则老用户升级后 Key 就"消失"了
        Assert.Equal("sk-legacy-plain", DpapiKeyProtector.Unprotect("sk-legacy-plain"));
    }

    [Fact]
    public void IsLegacyCipher_OnlyMatchesOldFormat()
    {
        Assert.True(DpapiKeyProtector.IsLegacyCipher("dpapi:AQAAANCMnd8BFdERjHoAwE="));
        Assert.False(DpapiKeyProtector.IsLegacyCipher("dpapi2:AQAAANCMnd8BFdERjHoAwE="));
        Assert.False(DpapiKeyProtector.IsLegacyCipher("sk-plain"));
        Assert.False(DpapiKeyProtector.IsLegacyCipher(""));
        Assert.False(DpapiKeyProtector.IsLegacyCipher(null));
    }

    [Fact]
    public void IsProtected_DetectsBothCipherFormats()
    {
        Assert.True(DpapiKeyProtector.IsProtected("dpapi:AQAA"));
        Assert.True(DpapiKeyProtector.IsProtected("dpapi2:AQAA"));
        Assert.False(DpapiKeyProtector.IsProtected("sk-plain"));
    }

    // ── 启动时的自动升级判定（AppSettings.NeedsKeyRewrite）─────────────

    [Theory]
    [InlineData("dpapi:AAAABBBB", "sk-old")]     // v1.1 旧密文（无熵）→ 需要升级
    [InlineData("sk-plain-text", "sk-old")]      // 更早的明文落盘 → 需要升级
    public void NeedsKeyRewrite_UpgradesLegacyStorage(string stored, string decrypted)
    {
        Assert.True(AppSettings.NeedsKeyRewrite(stored, decrypted));
    }

    [Fact]
    public void NeedsKeyRewrite_LeavesCurrentFormatAlone()
    {
        var current = DpapiKeyProtector.Protect("sk-current");

        Assert.False(AppSettings.NeedsKeyRewrite(current, "sk-current"));
    }

    [Theory]
    [InlineData("dpapi:AAAABBBB")]
    [InlineData("sk-plain-text")]
    public void NeedsKeyRewrite_DoesNotRewriteWhenDecryptFailed(string stored)
    {
        // 换用户/换机器时解不出来：保持原值，别把用户唯一一份密文抹成空串
        Assert.False(AppSettings.NeedsKeyRewrite(stored, ""));
    }

    [Fact]
    public void NeedsKeyRewrite_EmptyStorageNeedsNoRewrite()
    {
        Assert.False(AppSettings.NeedsKeyRewrite("", ""));
    }

    [Fact]
    public void Unprotect_CorruptedCipher_ReturnsEmptyInsteadOfThrowing()
    {
        // 换用户/换机器或密文损坏：视为"没有 Key"，由设置页引导用户重新填写
        Assert.Equal("", DpapiKeyProtector.Unprotect("dpapi2:这不是-base64"));
        Assert.Equal("", DpapiKeyProtector.Unprotect("dpapi:AAAA"));
    }

    // ── 老密文的端到端升级（决定"存量用户升级后 Key 会不会突然消失"）────────

    [Fact]
    public void LegacyCipher_IsDecryptedAndUpgradedToEntropyFormat()
    {
        // 造一个真·v1.1 密文（dpapi: 前缀、无附加熵），而不是拿坏 Base64 冒充
        var legacy = DpapiKeyProtector.ProtectLegacyForTests("sk-legacy-real-key");
        Assert.StartsWith("dpapi:", legacy);

        // 1) 旧密文必须解得出来（升级后用户不用重填 Key）
        var decrypted = DpapiKeyProtector.Unprotect(legacy);
        Assert.Equal("sk-legacy-real-key", decrypted);

        // 2) 上层据此判定"需要重写"（AppSettings 启动时原地升级）
        Assert.True(AppSettings.NeedsKeyRewrite(legacy, decrypted));

        // 3) 重写成带熵格式后仍能解回来，且不再触发重写（否则每次启动都会重写一遍）
        var upgraded = DpapiKeyProtector.Protect(decrypted);
        Assert.StartsWith("dpapi2:", upgraded);
        Assert.Equal("sk-legacy-real-key", DpapiKeyProtector.Unprotect(upgraded));
        Assert.False(AppSettings.NeedsKeyRewrite(upgraded, DpapiKeyProtector.Unprotect(upgraded)));
    }

    [Fact]
    public void EntropyFormat_IsNotReadableWithoutEntropy()
    {
        // 反向证据：新格式确实用了附加熵——把 dpapi2: 密文当成 dpapi: 老格式去解，
        // 必须解不出来（否则"带熵"这件事等于没做，同用户下的其它进程照样能解）
        var current = DpapiKeyProtector.Protect("sk-secret");
        var masqueraded = "dpapi:" + current.Substring("dpapi2:".Length);

        Assert.Equal("", DpapiKeyProtector.Unprotect(masqueraded));
    }

    [Fact]
    public void Fingerprint_IsStableIrreversibleAndDistinct()
    {
        var a1 = DpapiKeyProtector.Fingerprint("sk-aaaa");
        var a2 = DpapiKeyProtector.Fingerprint("sk-aaaa");
        var b = DpapiKeyProtector.Fingerprint("sk-bbbb");

        Assert.Equal(a1, a2);                     // 同一个 Key 指纹稳定（缓存校验依赖它）
        Assert.NotEqual(a1, b);
        Assert.DoesNotContain("sk-aaaa", a1);     // 指纹不可反推明文
        Assert.Equal(64, a1.Length);              // SHA-256 十六进制
        Assert.Equal("", DpapiKeyProtector.Fingerprint(""));
        Assert.Equal("", DpapiKeyProtector.Fingerprint(null));
    }
}
