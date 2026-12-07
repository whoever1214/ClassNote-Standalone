using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using ClassNote.Models;
using ClassNote.Services;
using ClassNote.ViewModels;
using Moq;
using Xunit;

namespace ClassNote.Tests.Views;

/// <summary>
/// 「重新生成」按钮的可用性**必须由 ViewModel 决定**，不能在 code-behind 里直接赋值。
///
/// 现场成因（v1.2 评审发现）：按钮上写着 <c>IsEnabled="{Binding CanRegenerate}"</c>，而
/// <c>NoteViewPage.RegenerateButton_Click</c> 在 <c>finally</c> 里做了
/// <c>RegenerateButton.IsEnabled = true;</c>。WPF 里**给带 OneWay 绑定的属性赋局部值会把绑定取代掉**，
/// 于是第一次点完「重新生成」绑定就永久失效——此后原料被清理（`CanRegenerate` 变 false）时
/// 按钮依然是亮的，用户能反复点，每点一次都白跑一趟（管线走到"没有素材"分支）。
///
/// 这里用真实 <see cref="Button"/> + 真实绑定验证 WPF 的这个行为（第二条用例即"机理证明"），
/// 并守住修复后的行为（第一、三条用例）。修复是让 code-behind 只驱动 VM 的
/// <see cref="NoteViewModel.IsRegenerating"/>，绑定表达式不再被任何人拆掉。
/// </summary>
[Collection(nameof(WpfUiCollection))]
public class NoteRegenerateButtonBindingTests
{
    /// <summary>按 XAML 里那行（<c>IsEnabled="{Binding IsRegenerateEnabled}"</c>）把按钮接起来。</summary>
    private static Button BuildBoundButton(NoteViewModel vm)
    {
        var button = new Button { DataContext = vm };
        BindingOperations.SetBinding(button, UIElement.IsEnabledProperty,
            new Binding(nameof(NoteViewModel.IsRegenerateEnabled)));
        return button;
    }

    [Fact]
    public void EnableState_FollowsViewModel_WhileBindingIsIntact()
    {
        WpfUi.Run(() =>
        {
            var vm = new NoteViewModel(Mock.Of<IApiService>());
            var button = BuildBoundButton(vm);

            Assert.True(button.IsEnabled);          // 默认：有原料（CanRegenerate 初值）+ 没在跑

            vm.IsRegenerating = true;
            Assert.False(button.IsEnabled);         // 正在跑 → 灰（防连点）

            vm.IsRegenerating = false;
            Assert.True(button.IsEnabled);
        });
    }

    /// <summary>
    /// **机理证明**：code-behind 里的 <c>button.IsEnabled = true</c> 会把绑定表达式拆掉，
    /// 之后 VM 再说什么按钮都不听了。这条用例描述 WPF 行为，也正是旧实现的 bug 成因。
    /// </summary>
    [Fact]
    public void LocalIsEnabledAssignment_ReplacesBinding_SoStateStopsFollowing()
    {
        WpfUi.Run(() =>
        {
            var vm = new NoteViewModel(Mock.Of<IApiService>());
            var button = BuildBoundButton(vm);

            button.IsEnabled = true;                // 旧实现 finally 里就是这么写的

            Assert.Null(BindingOperations.GetBindingExpression(button, UIElement.IsEnabledProperty));

            vm.IsRegenerating = true;               // VM 说"正在跑、该灰"
            Assert.True(button.IsEnabled);          // 按钮却依然亮着 —— 绑定已经没了
        });
    }

    [Fact]
    public async System.Threading.Tasks.Task CanRegenerate_GoesFalseWhenMaterialIsGone()
    {
        // 原料被清理后（v1.2 常态）按钮必须禁用：这是 RefreshRegenerateStateAsync 的契约
        var api = new Mock<IApiService>();
        api.Setup(a => a.GetNoteAsync(It.IsAny<Guid>()))
           .ReturnsAsync(new Note { SessionId = Guid.NewGuid(), Title = "英语", ContentMarkdown = null });
        api.Setup(a => a.HasMaterialAsync(It.IsAny<Guid>())).ReturnsAsync(false);

        var vm = new NoteViewModel(api.Object);
        await vm.LoadNoteAsync(Guid.NewGuid());

        Assert.False(vm.CanRegenerate);
        Assert.False(vm.IsRegenerateEnabled);
        Assert.Contains("无法重新生成", vm.RegenerateHint);
    }
}
