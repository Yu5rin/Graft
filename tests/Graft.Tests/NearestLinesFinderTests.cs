using FluentAssertions;
using Graft.Core;
using Xunit;

namespace Graft.Tests;

public class NearestLinesFinderTests
{
    private static readonly string[] File =
    {
        "def a():", "    pass", "", "for 品 in 在庫:", "    if 品.在庫数 < 品.発注点:", "        結果.append(品)", "return 結果",
    };

    [Fact(DisplayName = "少しだけ違う行でも、似た場所を指す")]
    public void 少し違う行の場所を指す()
    {
        var found = NearestLinesFinder.Find(File, new[] { "if 品.在庫数 <= 品.発注点 and 品.有効:", "    結果.append(品)" });

        found.Should().Be((4, 2));
    }

    [Fact(DisplayName = "似た行が無ければ何も指さない")]
    public void 似ていなければ指さない()
    {
        NearestLinesFinder.Find(File, new[] { "SELECT * FROM users;" }).Should().BeNull();
        NearestLinesFinder.Find(Array.Empty<string>(), new[] { "x" }).Should().BeNull();
        NearestLinesFinder.Find(File, new[] { "   " }).Should().BeNull();
    }

    [Fact(DisplayName = "SEARCHがファイルより長くても範囲はファイルに収まる")]
    public void 長いSEARCH()
    {
        NearestLinesFinder.Find(new[] { "alpha beta" }, new[] { "alpha beta!", "gamma" }).Should().Be((0, 1));
    }
}
