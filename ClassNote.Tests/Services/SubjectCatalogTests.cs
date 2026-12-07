using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// 科目判别结果的归一化（课表不填科目，v1.2）：模型给什么都得收敛成干净的学科名，
/// 判不出来就必须返回 null（保留「待识别」），绝不能猜。
/// </summary>
public class SubjectCatalogTests
{
    [Theory]
    [InlineData("数学", "数学")]
    [InlineData("数学\n", "数学")]
    [InlineData("  数学  ", "数学")]
    [InlineData("数学课", "数学")]
    [InlineData("科目：数学", "数学")]
    [InlineData("答案: 英语", "英语")]
    [InlineData("**物理**", "物理")]
    [InlineData("- 化学", "化学")]
    [InlineData("思想政治", "政治")]
    [InlineData("道德与法治", "政治")]
    [InlineData("biology", "生物")]
    public void Normalize_MapsRepliesToCanonicalSubjects(string reply, string expected)
    {
        Assert.Equal(expected, SubjectCatalog.Normalize(reply));
    }

    [Theory]
    [InlineData("这是一节数学课，讲的是函数", "数学")]
    [InlineData("本节内容是物理的受力分析", "物理")]
    public void Normalize_FindsSubjectInsideSentence(string reply, string expected)
    {
        Assert.Equal(expected, SubjectCatalog.Normalize(reply));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("无法判断")]
    [InlineData("不确定")]
    [InlineData("未知科目")]
    [InlineData("```")]
    public void Normalize_ReturnsNullWhenUndeterminable(string? reply)
    {
        Assert.Null(SubjectCatalog.Normalize(reply));
    }

    [Fact]
    public void Normalize_KeepsSubjectOutsideBuiltinList()
    {
        // 体育 / 音乐 / 信息技术 也是真实学科：短名词照收，不硬塞进九门里
        Assert.Equal("体育", SubjectCatalog.Normalize("体育"));
        Assert.Equal("信息技术", SubjectCatalog.Normalize("信息技术"));
    }

    [Fact]
    public void Normalize_RejectsTextWithoutAnySubject()
    {
        // 模型跑题却没给学科名：绝不能把整句话当科目名
        Assert.Null(SubjectCatalog.Normalize("这是一节非常好的课，老师讲得很清楚"));
        Assert.Null(SubjectCatalog.Normalize("abcdefghijklmn"));
    }

    [Fact]
    public void Normalize_RejectsAmbiguousReplyMentioningTwoSubjects()
    {
        // "物理与化学" / "生物化学" 这类同时提到多科的回答属于判不准，保留「待识别」等下次再判
        Assert.Null(SubjectCatalog.Normalize("物理与化学"));
    }

    [Fact]
    public void Normalize_PicksSubjectEvenWhenModelWrapsItInASentence()
    {
        // 模型爱写整句：只要句子里只有一个学科，取它即可（比丢弃这条判别结果有用）
        Assert.Equal("数学", SubjectCatalog.Normalize("这是一节非常好的数学课，老师讲得很清楚"));
        Assert.Equal("数学", SubjectCatalog.Normalize("数学(人教版)"));
    }

    [Fact]
    public void Pending_IsStableAndRecognised()
    {
        Assert.True(SubjectCatalog.IsPending(SubjectCatalog.Pending));
        Assert.True(SubjectCatalog.IsPending(" 待识别 "));
        Assert.False(SubjectCatalog.IsPending("数学"));
        Assert.False(SubjectCatalog.IsPending(""));
        Assert.False(SubjectCatalog.IsPending(null));
    }

    [Fact]
    public void Candidates_AreTheNineBuiltinSubjects()
    {
        Assert.Equal(9, SubjectCatalog.Candidates.Length);
        Assert.Contains("数学", SubjectCatalog.Candidates);
        // 提示词里列的候选必须包含全部九门（模型据此收敛答案）
        foreach (var subject in SubjectCatalog.Candidates)
            Assert.Contains(subject, SubjectCatalog.PromptCandidateList());
    }
}
