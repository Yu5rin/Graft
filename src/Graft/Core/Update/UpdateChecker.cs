using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Graft.Core.Update;

public enum UpdateCheckStatus
{
    Available,
    UpToDate,

    /// <summary>新しい版はあるが、照合値ファイルがまだそろっていない（配布物の準備中）。</summary>
    Preparing,

    Error,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateRelease? Release = null, string? Error = null, string? Detail = null);

/// <summary>最新版の確認。</summary>
public sealed class UpdateChecker(IUpdateTransport transport)
{
    /// <summary>確認全体の上限。プロキシが応答を返さないと、確認中の表示が終わらなくなるため。</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);

    public async Task<UpdateCheckResult> CheckAsync(UpdateSource source, string currentVersion, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            var release = await FetchLatestAsync(source, timeout.Token).ConfigureAwait(false);
            if (!UpdateVersion.TryParse(currentVersion, out var current))
            {
                return new UpdateCheckResult(UpdateCheckStatus.Error, Error: $"いまの版を読み取れません：{currentVersion}");
            }

            // 同じ版や古い版は入れない。
            if (release is null || !UpdateVersion.TryParse(release.Version, out var latest) || latest <= current)
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, release);
            }

            // GitHub ではリリースを作ってから添付し終えるまでの間もフィードに載る。照合値ファイルがそろうまでは知らせない。
            if (release.Sha256 is null && release.ChecksumUrl is { } checksumUrl)
            {
                string text;
                try
                {
                    text = await transport.ReadTextAsync(checksumUrl, timeout.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.Preparing, release);
                }

                var sha = UpdateFeedLogic.ParseChecksum(text, release.AssetName);
                if (sha is null)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.Preparing, release,
                        Detail: $"照合値ファイルの中身を読み取れません：{checksumUrl}");
                }

                release = release with { Sha256 = sha };
            }

            return new UpdateCheckResult(UpdateCheckStatus.Available, release);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return new UpdateCheckResult(UpdateCheckStatus.Error, Error: Describe(ex), Detail: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<UpdateRelease?> FetchLatestAsync(UpdateSource source, CancellationToken ct)
    {
        switch (source.Kind)
        {
            case UpdateSourceKind.GitHub:
                var xml = await transport.ReadTextAsync(source.AtomUrl, ct).ConfigureAwait(false);
                var latest = UpdateFeedLogic.LatestFromAtom(xml);
                return latest is null ? null : UpdateFeedLogic.ForGitHub(source, latest.Value.Tag, latest.Value.Version);
            case UpdateSourceKind.Manifest:
                return UpdateFeedLogic.ForManifest(source, await transport.ReadTextAsync(source.Location, ct).ConfigureAwait(false));
            default:
                var path = Path.Combine(source.Location, UpdateSource.ManifestFileName);
                return UpdateFeedLogic.ForManifest(source, await transport.ReadTextAsync(path, ct).ConfigureAwait(false));
        }
    }

    /// <summary>通信・共有フォルダ・内容の読み取りで起こりうる失敗か（それ以外は想定外として上へ投げる）。</summary>
    public static bool IsExpected(Exception ex) => ex is HttpRequestException or OperationCanceledException or TimeoutException
        or IOException or UnauthorizedAccessException or FormatException or JsonException;

    /// <summary>利用者向けの理由。</summary>
    public static string Describe(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } =>
            "プロキシの認証に失敗しました。社内のプロキシの設定を確認するか、管理者に共有フォルダからの更新を相談してください。",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "確認先が見つかりません（404）。設定の「確認先」を確認してください。",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } =>
            "確認先へのアクセスが拒否されました。時間をおいて試してください。",
        HttpRequestException { StatusCode: not null } => ex.Message,
        HttpRequestException => "確認先に接続できません。ネットワークやプロキシの設定を確認してください。",
        OperationCanceledException => "確認先から応答がありません（タイムアウト）。ネットワークやプロキシの設定を確認してください。",
        TimeoutException => ex.Message,
        FileNotFoundException or DirectoryNotFoundException => $"確認先のファイルが見つかりません：{ex.Message}",
        IOException or UnauthorizedAccessException => $"ファイルを読み書きできません：{ex.Message}",
        JsonException => $"latest.json を読めません：{ex.Message}",
        _ => ex.Message,
    };
}
