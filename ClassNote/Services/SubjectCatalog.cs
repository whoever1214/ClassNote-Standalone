using System;
using System.Linq;

namespace ClassNote.Services;

/// <summary>
/// 科目字典：内置 9 门常规学科 + 「待识别」占位名 + **由 LLM 判别结果归一化**。
///
/// 背景（v1.2）：课表不再要求用户填科目，只填时间段；到点自动录音时还不知道这是哪一科，
/// 会话先落在 <see cref="Pending"/> 上，录音结束后由 LLM 根据转写与课件内容判别科目，
/// 再把会话与笔记的科目改回真实名称。
/// </summary>
public static class SubjectCatalog
{
    /// <summary>
    /// 「科目未定」占位名。写进数据库的会话科目，用户可见（列表里显示"待识别"）。
    /// 判别成功后会被真实科目名替换；判别失败则一直保留，等下一次重试。
    /// </summary>
    public const string Pending = "待识别";

    /// <summary>内置学科（顺序即界面下拉顺序）。</summary>
    public static readonly string[] Candidates =
        { "语文", "数学", "英语", "物理", "化学", "生物", "历史", "政治", "地理" };

    /// <summary>常见别名 → 规范名（模型的回答不做严格约束，统一归到内置学科上）。</summary>
    private static readonly (string Alias, string Canonical)[] Aliases =
    {
        ("国语", "语文"), ("国文", "语文"), ("chinese", "语文"),
        ("math", "数学"), ("mathematics", "数学"), ("数学分析", "数学"), ("高数", "数学"),
        ("english", "英语"), ("英文", "英语"), ("外语", "英语"),
        ("physics", "物理"), ("物理学", "物理"),
        ("chemistry", "化学"), ("化学课", "化学"),
        ("biology", "生物"), ("生物学", "生物"),
        ("history", "历史"), ("历史学", "历史"),
        ("思想政治", "政治"), ("思想品德", "政治"), ("道德与法治", "政治"),
        ("道德与法制", "政治"), ("政治课", "政治"),
        ("geography", "地理"), ("地理学", "地理"),
    };

    /// <summary>模型明确表示"判断不出来"时的词，出现即视为未识别（而不是拿它当科目名）。</summary>
    private static readonly string[] UnknownMarkers =
    {
        "未知", "不确定", "无法确定", "无法判断", "判断不出", "看不出来", "无法识别",
        "不知道", "其他", "其它", "通用", "无",
    };

    /// <summary>该会话的科目是否仍待 LLM 判别。</summary>
    public static bool IsPending(string? course)
        => string.Equals((course ?? "").Trim(), Pending, StringComparison.Ordinal);

    /// <summary>
    /// 把模型回答（或任意文本）归一化成科目名。
    /// 识别不了时返回 <c>null</c>——调用方须保留 <see cref="Pending"/> 而不是猜一个。
    /// </summary>
    public static string? Normalize(string? reply)
    {
        var firstLine = FirstMeaningfulLine(reply);
        if (firstLine.Length == 0)
            return null;

        // ① 原样命中内置学科 / 别名
        if (TryMatchKnown(firstLine, out var known))
            return known;

        // ② 长句里带了学科名（"这是一节数学课"）：按最长匹配取，避免"生物化学"被取成"生物"
        var inSentence = LongestCandidateIn(firstLine);
        if (inSentence != null)
            return inSentence;

        // ③ 清理装饰后再试一遍
        var cleaned = Clean(firstLine);

        // ④ 明确说"不知道" → 不猜
        if (UnknownMarkers.Any(m => cleaned.Contains(m, StringComparison.Ordinal)))
            return null;

        if (TryMatchKnown(cleaned, out known))
            return known;

        // ⑤ 清理后仍出现内置学科名（如"物理与化学"这种同时提到两科的歧义句）→ 判不准，不猜
        if (Candidates.Any(c => cleaned.Contains(c, StringComparison.Ordinal)))
            return null;

        // ⑥ 内置学科之外的真实学科（体育 / 音乐 / 信息技术 …）：保留模型给的短名词
        return IsPlausibleSubjectName(cleaned) ? cleaned : null;
    }

    /// <summary>提示词里列的候选学科清单（"语文 / 数学 / …"）。</summary>
    public static string PromptCandidateList() => string.Join(" / ", Candidates);

    private static string FirstMeaningfulLine(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
            return "";
        foreach (var raw in reply.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            // 整行都是代码围栏 / 空标记时跳过
            if (line.StartsWith("```", StringComparison.Ordinal))
                continue;
            return line;
        }
        return "";
    }

    private static string Clean(string line)
    {
        var text = line.Trim();

        // 去掉 markdown 列表符号与强调标记
        text = text.TrimStart('#', '-', '*', '>', '+', '·', ' ', '\t');
        text = text.Replace("**", "").Replace("__", "").Replace("`", "");

        // "科目：数学" / "答案: 数学" → 取冒号后面的部分
        int colon = text.LastIndexOfAny(new[] { '：', ':' });
        if (colon >= 0 && colon < text.Length - 1)
            text = text[(colon + 1)..];

        text = text.Trim().Trim('“', '”', '"', '\'', '《', '》', '「', '」', '（', '）', '(', ')');

        // 去掉句末标点与语气
        text = text.TrimEnd('。', '！', '!', '.', '，', ',', '；', ';', '？', '?', '\u3000', ' ');

        // "数学课" / "数学的课" → "数学"
        if (text.Length > 2 && text.EndsWith("课", StringComparison.Ordinal))
            text = text[..^1];
        if (text.Length > 2 && text.EndsWith("学科", StringComparison.Ordinal))
            text = text[..^2];

        return text.Trim();
    }

    private static bool TryMatchKnown(string text, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;

        foreach (var candidate in Candidates)
        {
            if (string.Equals(text, candidate, StringComparison.Ordinal))
            {
                canonical = candidate;
                return true;
            }
        }

        var lowered = text.ToLowerInvariant();
        foreach (var (alias, name) in Aliases)
        {
            if (string.Equals(lowered, alias, StringComparison.Ordinal) ||
                string.Equals(text, alias, StringComparison.Ordinal))
            {
                canonical = name;
                return true;
            }
        }
        return false;
    }

    /// <summary>在长文本里找内置学科名（取最长命中，避免"生物化学"误判成"生物"）。</summary>
    private static string? LongestCandidateIn(string text)
    {
        string? best = null;
        foreach (var candidate in Candidates)
        {
            if (!text.Contains(candidate, StringComparison.Ordinal))
                continue;
            if (best == null || candidate.Length > best.Length)
                best = candidate;
        }
        // 只有"确实只提到一个学科"时才采信：同时出现两个学科（"物理与化学"）属于歧义，
        // 不猜——交给调用方保留占位名，下次重试再判。
        int hits = Candidates.Count(c => text.Contains(c, StringComparison.Ordinal));
        return hits == 1 ? best : null;
    }

    /// <summary>内置学科之外的短名词（体育 / 音乐 / 信息技术 / 美术…）是否像科目名。</summary>
    private static bool IsPlausibleSubjectName(string text)
    {
        if (text.Length is 0 or > 8)
            return false;
        // 必须全中文：混入英文/数字/符号的多半是模型跑题（"数学(人教版)" 已被 Clean 处理过括号）
        foreach (var c in text)
        {
            if (!IsCjk(c))
                return false;
        }
        // "数学课"这类已在 Clean 里剥掉；"课"单独出现说明没判断出科目
        return !text.Equals("课", StringComparison.Ordinal);
    }

    private static bool IsCjk(char c)
        => (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF);
}
