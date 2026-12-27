using System.Net;
using System.Net.Http;

namespace Graft.Core.Update;

/// <summary>更新で使う取得手段。テストは差し替えて、実際の確認先へつながないようにする。</summary>
public interface IUpdateTransport
{
    /// <summary>https の URL かフォルダ内のファイルを文字列として読む。</summary>
    Task<string> ReadTextAsync(string location, CancellationToken ct);

    /// <summary>https の URL かフォルダ内のファイルを <paramref name="destination"/> へ写す。進捗は 0〜1。</summary>
    Task FetchFileAsync(string location, string destination, IProgress<double>? progress, CancellationToken ct);
}

/// <summary>
/// 本番の取得手段。
/// ・OS のプロキシ設定に従い、認証つきプロキシにはサインイン中の資格情報で応答する。
/// ・全体の時間では区切らず、データが <see cref="StallTimeout"/> 届かなければ打ち切る
///   （回線が遅くても、進んでいる限り最後まで待つ）。共有フォルダからの写しも同じ。
/// </summary>
public sealed class UpdateTransport : IUpdateTransport
{
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private static readonly Lazy<HttpClient> SharedClient = new(CreateClient);

    private readonly HttpClient? _client;
    private readonly TimeSpan _stall;

    public UpdateTransport()
    {
        _stall = StallTimeout;
    }

    internal UpdateTransport(HttpClient client, TimeSpan stall)
    {
        _client = client;
        _stall = stall;
    }

    private HttpClient Client => _client ?? SharedClient.Value;

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var version = typeof(UpdateTransport).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Graft/{version}");
        return client;
    }

    private static bool IsWeb(string location) => location.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public async Task<string> ReadTextAsync(string location, CancellationToken ct)
    {
        if (!IsWeb(location))
        {
            // つながらない共有フォルダはファイルを開くところで長く止まる（非同期にならない）ので、別スレッドで読み、
            // 上限が来たら待つのをやめる。
            return await Task.Run(() => File.ReadAllText(location), ct).WaitAsync(ct).ConfigureAwait(false);
        }

        using var response = await Client.GetAsync(location, ct).ConfigureAwait(false);
        EnsureSuccess(response);
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public async Task FetchFileAsync(string location, string destination, IProgress<double>? progress, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_stall);
        try
        {
            if (IsWeb(location))
            {
                using var response = await Client.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                EnsureSuccess(response);
                await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                await CopyAsync(body, destination, response.Content.Headers.ContentLength, progress, stall).ConfigureAwait(false);
            }
            else
            {
                var source = await Task.Run(() => new FileStream(location, FileMode.Open, FileAccess.Read, FileShare.Read), stall.Token)
                    .WaitAsync(stall.Token).ConfigureAwait(false);
                await using (source.ConfigureAwait(false))
                {
                    await CopyAsync(source, destination, source.Length, progress, stall).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDelete(destination);
            throw new TimeoutException($"{(int)_stall.TotalSeconds}秒間データが届かなかったため中止しました。");
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    private async Task CopyAsync(Stream source, string destination, long? total, IProgress<double>? progress, CancellationTokenSource stall)
    {
        await using var target = File.Create(destination);
        var buffer = new byte[81920];
        long done = 0;
        while (true)
        {
            // 共有フォルダの読み取りは中断できないことがあるので、待つ側を打ち切れるようにする。
            var read = await source.ReadAsync(buffer, stall.Token).AsTask().WaitAsync(stall.Token).ConfigureAwait(false);
            if (read <= 0) break;
            stall.CancelAfter(_stall);
            await target.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
            done += read;
            if (total is > 0) progress?.Report(Math.Clamp((double)done / total.Value, 0, 1));
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"サーバーが HTTP {(int)response.StatusCode} を返しました。", null, response.StatusCode);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
