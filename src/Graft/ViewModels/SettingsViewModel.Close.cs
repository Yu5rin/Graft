using Graft.Platform;

namespace Graft.ViewModels;

/// <summary>設定画面を閉じるのを止めた理由（どのタブを見せるか）。</summary>
public enum SettingsCloseBlocker
{
    Template,
    Focus,
    Hook,
    Json,
}

/// <summary>
/// 設定画面を閉じるときの、保存していない内容の扱い。
///
/// ほとんどの項目は自動で保存するが、次の2つは利用者が「保存」を押すまで書かない。
/// 適用後に実行するコマンド（打ちかけの命令が実行されないように）と、settings.json の直接編集
/// （打ちかけは JSON として成り立たないことがある）。依頼文のテンプレートと観点は自動保存だが、
/// 内容が不正・ファイルに書けない、で保存できないことがある。どれも黙って捨てず、ここで確認する。
///
/// このViewModelはアプリに常駐し、画面は開くたびに作り直されるので、「破棄」では入力を
/// その場で保存済みの内容へ戻す。
/// </summary>
public sealed partial class SettingsViewModel
{
    /// <summary>
    /// 閉じてよければ null。閉じないとき（キャンセル・保存の失敗・検証の指摘）は、その場所を返す。
    /// 確認を先にすべて取り、1つでもキャンセルなら何も捨てない。保存を先に済ませ、
    /// 全部書けたときだけ破棄する。
    /// </summary>
    public async Task<SettingsCloseBlocker?> ConfirmCloseAsync()
    {
        var templates = await Templates.FlushAsync().ConfigureAwait(true);
        var focuses = await Focuses.FlushAsync().ConfigureAwait(true);

        var pending = new List<PendingEdit>();
        if (templates.Count > 0)
        {
            pending.Add(new PendingEdit(
                SettingsCloseBlocker.Template,
                "依頼文のテンプレート",
                $"テンプレート「{templates[0].Name}」の変更を保存できていません。\n{templates[0].Problem}",
                async () =>
                {
                    var rest = await Templates.FlushAsync().ConfigureAwait(true);
                    if (rest.Count > 0) Templates.SelectedTemplate = rest[0];
                    return rest.Count == 0;
                },
                () =>
                {
                    foreach (var entry in templates) entry.Revert();
                }));
        }

        if (focuses.Count > 0)
        {
            pending.Add(new PendingEdit(
                SettingsCloseBlocker.Focus,
                "依頼の観点",
                $"観点「{focuses[0].Name}」の変更を保存できていません。\n{focuses[0].Problem}",
                async () =>
                {
                    var rest = await Focuses.FlushAsync().ConfigureAwait(true);
                    if (rest.Count > 0) Focuses.SelectedFocus = rest[0];
                    return rest.Count == 0;
                },
                () =>
                {
                    foreach (var entry in focuses) entry.Revert();
                }));
        }

        if (Hooks.HasUnsavedChanges)
        {
            pending.Add(new PendingEdit(
                SettingsCloseBlocker.Hook,
                "適用後に実行するコマンド",
                $"「{Hooks.SelectedProject?.DisplayName}」のコマンドに、保存していない変更があります。",
                Hooks.TrySaveAsync,
                Hooks.DiscardChanges));
        }

        if (IsJsonDirty)
        {
            pending.Add(new PendingEdit(
                SettingsCloseBlocker.Json,
                "settings.json の直接編集",
                "settings.json の欄に、保存していない変更があります。",
                TrySaveJsonAsync,
                DiscardJsonEdit));
        }

        var saves = new List<PendingEdit>();
        var discards = new List<PendingEdit>();
        foreach (var edit in pending)
        {
            var choice = await _dialogService
                .ConfirmThreeWayAsync(edit.Title, edit.Message + "\n保存しますか？", "保存する", "破棄する")
                .ConfigureAwait(true);
            if (choice is null) return edit.Area;
            (choice.Value ? saves : discards).Add(edit);
        }

        foreach (var edit in saves)
        {
            if (!await edit.Save().ConfigureAwait(true)) return edit.Area;
        }

        foreach (var edit in discards) edit.Discard();
        return null;
    }

    private void DiscardJsonEdit()
    {
        JsonText = _savedJsonText;
        JsonParseError = null;
    }

    /// <summary>
    /// JSON の欄を保存する。解析できない・不正な値を既定値へ置き換えた、のときは false
    /// （画面を閉じずに、何が起きたかを見てもらう）。
    /// </summary>
    private async Task<bool> TrySaveJsonAsync()
    {
        await SaveJsonAsync().ConfigureAwait(true);
        return JsonParseError is null && ValidationIssues.Count == 0;
    }

    private sealed record PendingEdit(
        SettingsCloseBlocker Area, string Title, string Message, Func<Task<bool>> Save, Action Discard);
}
