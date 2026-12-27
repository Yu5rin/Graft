using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Graft.Core.Update;

/// <summary>確認でわかった最新版。</summary>
/// <param name="Version">版（"1.4.0"。先頭の v は付けない）。</param>
/// <param name="DownloadUrl">配布物の場所（https の URL か、フォルダの中のファイルのフルパス）。</param>
/// <param name="Sha256">照合値（小文字16進64文字）。GitHub では照合値ファイルから取るまで null。</param>
/// <param name="ChecksumUrl">照合値ファイル（.sha256）の場所。latest.json に照合値があるときは null。</param>
/// <param name="Notes">更新内容（あれば）。</param>
/// <param name="PageUrl">利用者に案内するページやフォルダ。</param>
public sealed record UpdateRelease(
    string Version, string DownloadUrl, string? Sha256, string? ChecksumUrl, string? Notes, string PageUrl)
{
    public string AssetName => UpdateSource.AssetFileName(Version);
}

/// <summary>通信を含まない判定（テストできるようにするため分けてある）。</summary>
public static partial class UpdateFeedLogic
{
    /// <summary>
    /// Atom フィードから、解釈できる正式版のうち最大の版のタグを取り出す。並び順には頼らない
    /// （リリースの削除や作り直しで並びが変わることがある）。1つも無ければ null。
    /// Atom でないもの（社内の認証ページなどが 200 で返った HTML）は <see cref="FormatException"/> にする。
    /// 「最新です」と取り違えないようにするため。
    /// </summary>
    public static (string Tag, UpdateVersion Version)? LatestFromAtom(string xml)
    {
        const string notAtom = "確認先から返ってきた内容が Atom フィードではありません（社内の認証ページなどが返っている可能性があります）。";
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new FormatException(notAtom, ex);
        }

        if (doc.Root is not { } root || root.Name != XName.Get("feed", "http://www.w3.org/2005/Atom"))
        {
            throw new FormatException(notAtom);
        }

        (string, UpdateVersion)? best = null;
        foreach (var link in doc.Descendants().Where(e => e.Name.LocalName == "link"))
        {
            var href = link.Attribute("href")?.Value;
            var m = href is null ? null : TagInUrl().Match(href);
            if (m is null || !m.Success) continue;

            var tag = Uri.UnescapeDataString(m.Groups[1].Value);
            // UpdateVersion は "-beta" などの付いた版を解釈しないので、正式版だけが残る。
            if (UpdateVersion.TryParse(tag, out var v) && (best is null || v > best.Value.Item2))
            {
                best = (tag, v);
            }
        }

        return best;
    }

    /// <summary>
    /// 照合値ファイルの中身（sha256sum の書式「値  ファイル名」か値だけ）から照合値を取り出す。
    /// ファイル名が書かれていて違うものは使わない。
    /// </summary>
    public static string? ParseChecksum(string text, string expectedFileName)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF').Trim();
            var m = Sha256Line().Match(line);
            if (!m.Success) continue;

            var name = m.Groups[2].Value.TrimStart('*').Trim();
            if (name.Length == 0 || string.Equals(name, expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return m.Groups[1].Value.ToLowerInvariant();
            }
        }

        return null;
    }

    /// <summary>GitHub の最新版の情報を組み立てる。配布物と照合値の URL は API に聞かず規則で作る。</summary>
    public static UpdateRelease ForGitHub(UpdateSource source, string tag, UpdateVersion version)
    {
        var name = UpdateSource.AssetFileName(version.ToString());
        var url = $"{source.Location}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}";
        return new UpdateRelease(version.ToString(), url, null, url + ".sha256", null,
            $"{source.Location}/releases/tag/{Uri.EscapeDataString(tag)}");
    }

    /// <summary>
    /// latest.json を読む。形式：{ "version": "1.4.0", "file": "Graft-1.4.0-win-x64.zip", "sha256": "…", "notes": "…" }。
    /// file は latest.json と同じ場所のファイル名だけ（確認先を書き換えられたときに、よその配布物を入れられないように）。
    /// </summary>
    public static UpdateRelease ForManifest(UpdateSource source, string json)
    {
        using var doc = JsonDocument.Parse(json.TrimStart('\uFEFF'));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("latest.json の中身が JSON のオブジェクト（{ … }）ではありません。");
        }

        string? Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        var versionText = Str("version") ?? throw new FormatException("latest.json に version がありません。");
        if (!UpdateVersion.TryParse(versionText, out var version))
        {
            throw new FormatException($"latest.json の version を版として読めません：{versionText}");
        }

        var file = Str("file") ?? UpdateSource.AssetFileName(version.ToString());
        if (file.Length == 0 || file.IndexOfAny(['/', '\\', ':']) >= 0 || file.Contains("..", StringComparison.Ordinal))
        {
            throw new FormatException("latest.json の file には、同じ場所にあるファイルの名前だけを書いてください。");
        }

        var sha = Str("sha256")?.Trim().ToLowerInvariant();
        if (sha is null || !Sha256Hex().IsMatch(sha))
        {
            throw new FormatException("latest.json に正しい sha256（64桁の16進）がありません。");
        }

        var download = source.Kind == UpdateSourceKind.Folder
            ? Path.Combine(source.Location, file)
            : new Uri(new Uri(source.Location), Uri.EscapeDataString(file)).AbsoluteUri;

        return new UpdateRelease(version.ToString(), download, sha, null, Str("notes") is { Length: > 0 } n ? n : null, source.PageUrl);
    }

    [GeneratedRegex(@"/releases/tag/([^/?#]+)")]
    private static partial Regex TagInUrl();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})(?:\s+(.*))?$")]
    private static partial Regex Sha256Line();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();
}
