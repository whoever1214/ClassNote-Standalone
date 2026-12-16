using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// 「设置」里 API Key 输入框的覆盖语义（v1.2.1）：
/// 留空 = 保留已保存的 Key；重新填写 = 覆盖。覆盖规则弄错会让用户"Key 突然没了"。
/// </summary>
public class ApiKeyInputTests
{
    [Fact]
    public void Resolve_EmptyInput_KeepsSavedKey()
    {
        Assert.Equal("sk-saved", ApiKeyInput.Resolve("", "sk-saved"));
        Assert.Equal("sk-saved", ApiKeyInput.Resolve(null, "sk-saved"));
        Assert.Equal("sk-saved", ApiKeyInput.Resolve("   ", "sk-saved"));
    }

    [Fact]
    public void Resolve_TypedInput_OverwritesSavedKey()
    {
        Assert.Equal("sk-new", ApiKeyInput.Resolve("sk-new", "sk-saved"));
        Assert.Equal("sk-new", ApiKeyInput.Resolve("  sk-new  ", "sk-saved"));
    }

    [Fact]
    public void Resolve_EmptyAndNoSaved_StaysEmpty()
    {
        Assert.Equal("", ApiKeyInput.Resolve("", ""));
        Assert.Equal("", ApiKeyInput.Resolve(null, null));
    }

    [Fact]
    public void Overrides_OnlyWhenNonBlankTyped()
    {
        Assert.True(ApiKeyInput.Overrides("sk-new"));
        Assert.False(ApiKeyInput.Overrides(""));
        Assert.False(ApiKeyInput.Overrides(null));
        Assert.False(ApiKeyInput.Overrides("   "));
    }
}
