using Avalonia.Headless;
using Avalonia.Threading;
using FluentAssertions;
using Xunit;

namespace Graft.UiTests;

/// <summary>
/// テストの片づけが途中で失敗しても、次のテストが止まらないことを確かめる。
///
/// Avalonia.Headless（11.2.3）は、テストの終了時にフォントなどの部品を外してから、残っていた
/// 画面の処理を実行する。そこで例外が起きると（実測では、AvaloniaEditの本文の描画が
/// IFontManagerImpl を見つけられない）片づけが打ち切られ、同期の仕組みが古い画面担当に
/// 結び付いたまま次のテストへ残る。次のテストの非同期の続きは二度と戻らず、CIが
/// 「90秒無応答」で止まっていた。<see cref="TestAppBuilder"/> の付け直しがこれを防ぐ。
/// </summary>
public class HeadlessSessionContextTests
{
    [Fact(DisplayName = "前のテストの片づけが失敗しても、次のテストの非同期処理は戻ってくる")]
    public async Task 片づけ失敗の後も戻ってくる()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(HeadlessSessionContextTests).Assembly);

        // 片づけのときに実行され、例外を出す処理を残して終える。
        await session.Dispatch(
            () => Dispatcher.UIThread.Post(
                () => throw new InvalidOperationException("片づけの失敗を模す"), DispatcherPriority.Render),
            CancellationToken.None);

        var next = session.Dispatch(
            async () =>
            {
                await Task.Delay(20).ConfigureAwait(true);
                return true;
            },
            CancellationToken.None);

        (await next.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
    }
}
