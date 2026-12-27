namespace Graft.Core.Update;

/// <summary>更新の確認先の種類。</summary>
public enum UpdateSourceKind
{
    /// <summary>GitHub のリリース（既定）。API ではなく Atom フィードで確認し、配布物の URL は規則で組み立てる。</summary>
    GitHub,

    /// <summary>社内の Web サーバーなどに置いた latest.json（https）。</summary>
    Manifest,

    /// <summary>社内の共有フォルダやローカルのフォルダ（latest.json と配布物を置く）。</summary>
    Folder,
}

/// <summary>
/// 更新の確認先。設定の文字列から決める（方式は Yu5rin/Sash と同じ）。
/// ・空 → GitHub（既定）
/// ・https:// で始まる → latest.json の URL（末尾がフォルダなら latest.json を補う。github.com のリポジトリなら GitHub 方式）
/// ・それ以外（\\server\share\Graft、C:\Graft\updates など）→ フォルダ（完全なパスだけ）
/// </summary>
public sealed record UpdateSource(UpdateSourceKind Kind, string Location)
{
    public const string DefaultOwner = "Yu5rin";
    public const string DefaultRepo = "Graft";
    public const string ManifestFileName = "latest.json";

    /// <summary>
    /// 1.3.x までの既定値（<c>update.checkUrl</c>）。利用者の settings.json にはこの文字列がそのまま
    /// 保存されているので、「空欄（既定）」として扱う。
    /// </summary>
    public const string LegacyDefaultCheckUrl = "https://api.github.com/repos/Yu5rin/Graft/releases/latest";

    public static UpdateSource Default { get; } = new(UpdateSourceKind.GitHub, $"https://github.com/{DefaultOwner}/{DefaultRepo}");

    /// <summary>確認先を読み取る。使えない指定は <see cref="FormatException"/>（文言は利用者向けの日本語）。</summary>
    public static UpdateSource Parse(string? text)
    {
        var s = text?.Trim() ?? "";
        if (s.Length == 0 || string.Equals(s, LegacyDefaultCheckUrl, StringComparison.OrdinalIgnoreCase))
        {
            return Default;
        }

        // 「://」を含むものは URL として扱い、https 以外は断る（file:// や ftp:// をフォルダ扱いしないため）。
        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
            {
                throw new FormatException($"確認先の URL を読めません：{s}");
            }

            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                throw new FormatException(uri.Scheme == Uri.UriSchemeHttp
                    ? "確認先には https の URL を指定してください（http は途中で書き換えられるおそれがあるため使えません）。"
                    : $"確認先に使える URL は https だけです：{s}");
            }

            var seg = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) && seg.Length >= 2)
            {
                return new UpdateSource(UpdateSourceKind.GitHub, $"https://github.com/{seg[0]}/{seg[1]}");
            }

            // 1.3.x の書き方（GitHub の API の URL）を別のリポジトリに向けていた場合は、同じリポジトリの GitHub 方式にする。
            if (string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
                && seg.Length >= 3 && string.Equals(seg[0], "repos", StringComparison.OrdinalIgnoreCase))
            {
                return new UpdateSource(UpdateSourceKind.GitHub, $"https://github.com/{seg[1]}/{seg[2]}");
            }

            // .json で終わるかはパスの部分だけで判断する（?token=… などのクエリが付いていても見誤らないように）。
            if (uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                return new UpdateSource(UpdateSourceKind.Manifest, uri.AbsoluteUri);
            }

            var builder = new UriBuilder(uri) { Path = uri.AbsolutePath.TrimEnd('/') + "/" + ManifestFileName };
            return new UpdateSource(UpdateSourceKind.Manifest, builder.Uri.AbsoluteUri);
        }

        // フォルダは完全なパス（C:\… か \\server\share\…）だけ。相対パスは起動時の作業フォルダしだいで別の場所を指す。
        if (!IsFullyQualifiedFolder(s))
        {
            throw new FormatException($"確認先のフォルダは、ドライブ名から始まるパスか \\\\server\\share の形で指定してください：{s}");
        }

        return new UpdateSource(UpdateSourceKind.Folder, s);
    }

    private static bool IsFullyQualifiedFolder(string s)
    {
        if (s.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return s.Length > 2 && s[2] is not '\\' and not '/';
        }

        if (s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] is '\\' or '/')
        {
            return true;
        }

        // テストを Linux でも動かすため、実行中の OS の規則も見る。
        return !OperatingSystem.IsWindows() && Path.IsPathFullyQualified(s);
    }

    /// <summary>配布物のファイル名。1.3.x の更新処理もこの名前を前提にしているので変えないこと。</summary>
    public static string AssetFileName(string version) => $"Graft-{version}-win-x64.zip";

    public string AtomUrl => $"{Location}/releases.atom";

    /// <summary>「配布元を開く」で案内する場所。</summary>
    public string PageUrl => Kind switch
    {
        UpdateSourceKind.GitHub => $"{Location}/releases/latest",
        UpdateSourceKind.Manifest => new Uri(new Uri(Location), ".").AbsoluteUri,
        _ => Location,
    };
}
