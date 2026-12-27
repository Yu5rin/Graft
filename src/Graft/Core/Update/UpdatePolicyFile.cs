using System.Text.Json;

namespace Graft.Core.Update;

/// <summary>
/// 管理者が Graft.exe の横に置く設定ファイル（Graft.update.json）。利用者の設定より優先する。
/// 例：{ "source": "\\\\fileserver\\tools\\Graft", "checkOnStartup": true }／{ "disabled": true }
/// 壊れていたら更新を止める（意図しない確認先へ行かないよう安全側に倒す）。
/// </summary>
public sealed record UpdatePolicyFile(string? Source, bool? CheckOnStartup, bool Disabled)
{
    public const string FileName = "Graft.update.json";

    public static UpdatePolicyFile? Load(string exeDirectory)
    {
        var path = Path.Combine(exeDirectory, FileName);
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(
                File.ReadAllText(path),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return new UpdatePolicyFile(null, null, true);

            string? source = null;
            bool? check = null;
            var disabled = false;
            if (r.TryGetProperty("source", out var s))
            {
                if (s.ValueKind != JsonValueKind.String) return new UpdatePolicyFile(null, null, true);
                source = s.GetString();
            }

            if (r.TryGetProperty("checkOnStartup", out var c))
            {
                if (c.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new UpdatePolicyFile(null, null, true);
                check = c.GetBoolean();
            }

            if (r.TryGetProperty("disabled", out var d))
            {
                if (d.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new UpdatePolicyFile(null, null, true);
                disabled = d.GetBoolean();
            }

            return new UpdatePolicyFile(source, check, disabled);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new UpdatePolicyFile(null, null, true);
        }
    }
}
