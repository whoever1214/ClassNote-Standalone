namespace ClassNote.Services;

/// <summary>
/// 「设置」里 API Key 输入框的语义（v1.2.1）：
/// · 已保存的 Key **永不回显**到输入框（打开设置时输入框是空的——教室一体机 / 投屏时旁人看不到）；
/// · 输入框留空 = 保持已保存的 Key 不变（用户只是来改别的设置，不会把 Key 洗掉）；
/// · 重新填写 = 覆盖已保存的 Key。
/// 纯函数，便于单测：覆盖规则弄错会让用户"Key 突然没了"。
/// </summary>
public static class ApiKeyInput
{
    /// <summary>保存时写入设置的值：输入框留空则保留已保存的 Key，否则用新填写的覆盖。</summary>
    public static string Resolve(string? typed, string? saved)
    {
        var t = (typed ?? "").Trim();
        return t.Length > 0 ? t : (saved ?? "");
    }

    /// <summary>用户这次是否填了新的 Key（决定是否覆盖已保存的值）。</summary>
    public static bool Overrides(string? typed) => !string.IsNullOrWhiteSpace(typed);
}
