namespace Graft.Core;

/// <summary>
/// 一致しなかった SEARCH 部に、対象ファイルの中で最も似ている連続した行を探す。直し画面が
/// その行へ送って色を付け、「ここに合わせる」で差し替えるためだけに使う（適用の判定には使わない）。
///
/// 段階5の <see cref="SimilarityScorer"/> を使わないのは、あちらが行の完全一致を単位にした編集距離で、
/// 1行の SEARCH が少しだけ違う（いちばん多い失敗）と、どの行も類似度0になり場所を示せないため。
/// ここは行の中の2文字組の重なりで比べる。比べるのは SEARCH の先頭から最大 <see cref="MaxSearchLines"/>
/// 行だけにして、10万行のファイルでも比較を数百万回に抑える。
/// </summary>
public static class NearestLinesFinder
{
    private const int MaxSearchLines = 20;

    // これより低い一致は「似ている」と示すとかえって迷わせるので、何も指さない。
    private const double MinimumScore = 0.4;

    /// <summary>最も似た行の範囲（開始は0始まり）。それらしい場所が無ければ null。</summary>
    public static (int Start, int Count)? Find(IReadOnlyList<string> fileLines, IReadOnlyList<string> searchLines)
    {
        if (fileLines.Count == 0 || searchLines.Count == 0) return null;

        var targets = new List<(int Offset, int[] Grams)>();
        for (var i = 0; i < searchLines.Count && targets.Count < MaxSearchLines; i++)
        {
            var grams = Bigrams(searchLines[i]);
            if (grams.Length > 0) targets.Add((i, grams));
        }

        if (targets.Count == 0) return null;

        var file = new int[fileLines.Count][];
        for (var i = 0; i < file.Length; i++) file[i] = Bigrams(fileLines[i]);

        var bestScore = 0.0;
        var bestStart = -1;
        var lastStart = Math.Max(0, fileLines.Count - searchLines.Count);
        for (var start = 0; start <= lastStart; start++)
        {
            var sum = 0.0;
            foreach (var (offset, grams) in targets)
            {
                if (start + offset < file.Length) sum += Dice(grams, file[start + offset]);
            }

            if (sum > bestScore)
            {
                bestScore = sum;
                bestStart = start;
            }
        }

        return bestStart < 0 || bestScore / targets.Count < MinimumScore
            ? null
            : (bestStart, Math.Min(searchLines.Count, fileLines.Count - bestStart));
    }

    // 前後の空白を除いた2文字組を、重なりを数えやすいように整列した整数で持つ。
    private static int[] Bigrams(string line)
    {
        var text = line.Trim();
        if (text.Length == 0) return Array.Empty<int>();
        if (text.Length == 1) return new[] { (int)text[0] };

        var grams = new int[text.Length - 1];
        for (var i = 0; i < grams.Length; i++) grams[i] = (text[i] << 16) | text[i + 1];
        Array.Sort(grams);
        return grams;
    }

    private static double Dice(int[] a, int[] b)
    {
        if (b.Length == 0) return 0;

        var common = 0;
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
        {
            if (a[i] == b[j]) { common++; i++; j++; }
            else if (a[i] < b[j]) i++;
            else j++;
        }

        return 2.0 * common / (a.Length + b.Length);
    }
}
