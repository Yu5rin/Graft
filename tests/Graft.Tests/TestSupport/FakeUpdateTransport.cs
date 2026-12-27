using System.Net;
using System.Net.Http;
using Graft.Core.Update;

namespace Graft.Tests.TestSupport;

/// <summary>通信の代わり。登録していない場所は 404。実際の確認先へはつながない。</summary>
public sealed class FakeUpdateTransport : IUpdateTransport
{
    private readonly Dictionary<string, string> _texts = new();

    public string this[string location] { set => _texts[location] = value; }

    public Exception? Failure { get; set; }

    public Task<string> ReadTextAsync(string location, CancellationToken ct)
    {
        if (Failure is not null) return Task.FromException<string>(Failure);
        return _texts.TryGetValue(location, out var text)
            ? Task.FromResult(text)
            : Task.FromException<string>(new HttpRequestException("404", null, HttpStatusCode.NotFound));
    }

    public Task FetchFileAsync(string location, string destination, IProgress<double>? progress, CancellationToken ct)
        => Task.FromException(new HttpRequestException("404", null, HttpStatusCode.NotFound));
}
