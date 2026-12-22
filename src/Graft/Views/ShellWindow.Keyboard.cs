using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit.Editing;
using Graft.ViewModels;

namespace Graft.Views;

/// <summary>
/// <see cref="ShellWindow"/> のキーボード操作（仕様書9.5・附録A「キーマップ移行」）を担う分割
/// ファイル（1ファイル400行上限のため）。エディタが処理すべきキー（Ctrl+F/H/G/W/Tab/
/// Ctrl+/・Ctrl+Space等）はここで一切横取りしない。フォーカスがエディタ内か、通常の
/// テキスト入力欄（TextBox等）かは <see cref="IsTextInput"/> で判定する。
///
/// v2.0のWPF版からの移植（19章 L3）。PreviewKeyDown が無いためトンネリング段階の
/// KeyDown を AddHandler で購読し、Keyboard.FocusedElement は
/// <see cref="TopLevel.FocusManager"/> から取得する。AvaloniaEditのTextAreaは
/// TextBoxを継承しないため、v2.0のWPF版と同様にエディタ領域（EditorHost）への包含でも判定する。
/// </summary>
public partial class ShellWindow
{
    private void OnTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ShellViewModel) return;

        // 画面上のチュートリアル（コーチマーク）実行中は、Escでの中断のみをここで処理し
        // （Handled=trueにする）、それ以外のキーはHandledにせずそのまま素通りさせる。
        // こうすることで、以降のCtrl+Enter（適用）等Graft自体のショートカット処理
        // （このメソッドの続き）には到達させず、背後のショートカットがチュートリアルの
        // 進行と競合してサンプル以外の状態を壊すことを防ぎつつ、TutorialOverlay側の
        // 既定ボタン（PrimaryButton、フォーカス済み）に対するEnter等の通常のキー操作は
        // 妨げない（実際の操作は必ず吹き出し内のボタンから行わせる設計。ShellWindow.
        // Tutorial.csのクラスコメント参照）。
        if (_tutorialActive)
        {
            if (e.Key == Key.Escape)
            {
                _ = ExitTutorialFromKeyboardAsync();
                e.Handled = true;
            }
            return;
        }

        // クイックオープン（Ctrl+P）が開いている間は、上下キー・Enter・Escapeを
        // フォーカス位置に関わらずここで処理する。検索ボックス（TextBox）へフォーカスが
        // あってもトンネリング段階のこのハンドラが先に届くため、他の分岐より前に判定する。
        if (ViewModel.QuickOpen.IsOpen && HandleQuickOpenKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        // 機能改善: コマンドパレット（Ctrl+Shift+P）が開いている間も同様に、上下キー・Enter・
        // Escapeをフォーカス位置に関わらずここで処理する（QuickOpenと同じ理由）。
        if (ViewModel.CommandPalette.IsOpen && HandleCommandPaletteKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            // Markdownプレビュー機能: このハンドラはShellWindow（EditorPaneの祖先）に付いており、
            // トンネリング段階ではEditorPane自身のOnTunnelKeyDownより先に実行される。無条件に
            // ここでHandled=trueにすると、検索・置換オーバーレイを閉じるEsc（SearchOverlay.
            // axaml.cs）やMarkdownプレビューの編集→プレビュー復帰Esc（EditorPane.MarkdownPreview.cs
            // TryHandleMarkdownPreviewEscape）に一切Escapeが届かなくなる（実機検証で発覚。
            // ヘッドレスUIテストはEditorPane単体で組み立てるため、この祖先経由の競合は
            // 検出できていなかった）。それらのエディタ内Esc機能を優先すべき状況では、ここでは
            // 何もせずそのままトンネルの続き（EditorPane側）へ委ねる。
            if (ShouldDeferEscapeToEditor()) return;

            // Escは「いちばん手前のものを1つ閉じる」だけに使い、解析結果は破棄しない。
            // 以前は何にフォーカスがあってもここで破棄しており、絞り込み欄で文字を消そうとした
            // だけ・プロンプトのポップアップを閉じようとしただけで、解析結果が確認なしに消えた
            // （実機で確認済み。しかも取り消す手段が無かった）。破棄は接ぎ木パネルの「破棄」
            // ボタンとコマンドパレットから行う（どちらも数秒だけ「元に戻す」が出る）。
            e.Handled = CloseTopmostOnEscape();
            return;
        }

        // 取扱説明書機能: F1はOSの慣習どおりヘルプを開く唯一の目的のキーで、他のどの操作とも
        // 衝突しない。そのためCtrl系ショートカット（HandleUnconditionalShortcut）やテキスト入力欄
        // 判定（inTextInput）を経由せず、ここで無条件に処理する。エディタ内・ダイアログの
        // 入力欄にフォーカスがあっても取扱説明書を開けるのが自然なため。
        if (e.Key == Key.F1)
        {
            ViewModel.OpenManualCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F6)
        {
            CyclePaneFocus();
            e.Handled = true;
            return;
        }

        // 9.5: Ctrl+Shift+V/C/H/E/F・Ctrl+Alt+Z/1〜9・Ctrl+J・Ctrl+S はエディタの標準操作と
        // 衝突しない組み合わせのため、フォーカス位置に関わらずシェル側で処理する。
        if (HandleUnconditionalShortcut(e.Key, e.KeyModifiers))
        {
            e.Handled = true;
            return;
        }

        var focused = FocusManager?.GetFocusedElement() as Visual;
        var inTextInput = IsTextInput(focused) || IsDescendant(focused, EditorHost);

        if (e.Key == Key.Space && !inTextInput && IsDescendant(focused, GraftPanelControl.ListBoxElement))
        {
            ViewModel.Graft.SelectedBlock?.Toggle();
            e.Handled = true;
            return;
        }

        // 不具合修正（実機報告）: Markdownプレビュー表示中はCtrl+Z/Ctrl+Yがどこにも
        // 届かず、プレビューのチェックボックスON/OFFを取り消せなかった。真因・詳細は
        // EditorPane.MarkdownPreview.cs の TryHandleMarkdownPreviewUndoRedo 参照。
        // エクスプローラの削除の取り消し（Ctrl+Z、直下の分岐）・テキスト入力欄の取り消しは
        // 対象外にする（そちらへフォーカスがあるときはこの分岐へ入らせない）。
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.Z or Key.Y
            && !IsTextInput(focused) && !IsDescendant(focused, ExplorerViewControl)
            && EditorHost.Child is EditorPane markdownPane
            && markdownPane.TryHandleMarkdownPreviewUndoRedo(redo: e.Key == Key.Y))
        {
            e.Handled = true;
            return;
        }

        if (inTextInput)
        {
            // Ctrl+F/H/G/W/Tab/Ctrl+//Ctrl+Space、Ctrl+Z/Y（アンドゥ/リドゥ）等は
            // エディタ・テキストボックスの既定処理に委ねる（9.5）。
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control)
        {
            // 課題2: エクスプローラにフォーカスがあるときのCtrl+Zは「削除の取り消し」に使うため、
            // ここでは横取りしない（Handledをtrueにしない）。ExplorerView.axamlの
            // UserControl.KeyBindings（バブリング段階）へそのまま届かせ、
            // ExplorerViewModel.UndoDeleteCommandを実行させる。エディタ内のCtrl+Z
            // （テキストの取り消し）はこれより前のinTextInput分岐で既に処理済みのため衝突しない。
            if (e.Key == Key.Z && IsDescendant(focused, ExplorerViewControl)) return;

            e.Handled = HandlePlainCtrlGatedShortcut(e);
            return;
        }
    }

    /// <summary>
    /// Escで「いちばん手前のもの」を1つだけ閉じる。手前にあるものの順は、
    /// (1) 開いているポップアップ（依頼文のテンプレート選択。「？」メニューは標準のMenuFlyoutで、自分でEscを処理する）、
    /// (2) 文字の入っている絞り込み・検索欄（<see cref="EscapeClearBehavior"/>の目印つき）。
    /// どれも無ければ何もしない（false。解析結果は破棄しない）。
    /// ComboBoxの一覧・右クリックメニュー等のAvalonia標準のポップアップは、別のウィンドウ
    /// （PopupRoot）側で自分のEscを処理するため、ここには届かない。
    /// </summary>
    private bool CloseTopmostOnEscape()
    {
        if (ViewModel.Graft.PromptCopy is { IsOpen: true } promptCopy)
        {
            promptCopy.IsOpen = false;
            return true;
        }

        var focused = FocusManager?.GetFocusedElement() as Visual;
        while (focused is not null)
        {
            if (focused is TextBox { Text.Length: > 0 } box && EscapeClearBehavior.GetEnabled(box))
            {
                box.Text = string.Empty;
                return true;
            }
            focused = focused.GetVisualParent();
        }

        return false;
    }

    /// <summary>
    /// Markdownプレビュー機能: Escapeを「キューの破棄」として処理せず、エディタ領域
    /// （<see cref="EditorPane"/>自身のOnTunnelKeyDown）へ譲るべきかどうかを判定する。
    /// - 検索・置換オーバーレイが開いている間はそちらのEscを優先する（既存機能、4.4節）。
    /// - アクティブタブがMarkdown（.md）文書タブで、かつ編集モード中（プレビュー中でない・
    ///   サイズ上限で編集固定でもない）なら、プレビューへ戻るEscを優先する。
    /// どちらにも該当しなければfalse（従来どおりキューの破棄を実行する）。
    /// </summary>
    private bool ShouldDeferEscapeToEditor()
    {
        if (EditorHost.Child is not EditorPane pane) return false;
        if (pane.Search.IsOpen) return true;

        var tab = ViewModel.Editor.ActiveTab;
        return tab is { Kind: EditorTabKind.Document, IsMarkdownFile: true, MarkdownPreviewUnavailable: false }
               && !tab.ShowMarkdownPreview;
    }

    /// <summary>Ctrl+Shift+*・Ctrl+Alt+*・一部の素のCtrl+*（J/S/Enter）をフォーカス位置に関係なく処理する。</summary>
    private bool HandleUnconditionalShortcut(Key key, KeyModifiers mods)
    {
        if (mods == (KeyModifiers.Control | KeyModifiers.Shift)) return HandleCtrlShiftShortcut(key);
        if (mods == (KeyModifiers.Control | KeyModifiers.Alt)) return HandleCtrlAltShortcut(key);
        if (mods == KeyModifiers.Control) return HandlePlainCtrlUnconditionalShortcut(key);
        return false;
    }

    private bool HandleCtrlShiftShortcut(Key key)
    {
        switch (key)
        {
            case Key.C: ViewModel.Graft.CopyPromptCommand.Execute(null); return true;
            case Key.V: ViewModel.Graft.PasteAndParseCommand.Execute(null); return true; // 素のCtrl+Vから変更（9.5）。
            case Key.H: ViewModel.Graft.ShowHistoryCommand.Execute(null); return true; // Ctrl+Hから変更（9.5）。
            // 「開く」操作なので、表示中でも畳まずフォーカスを移す（ShellViewModel.ShowSideView）。
            case Key.E: ViewModel.ShowSideView(SideViewKind.Explorer); return true;
            case Key.F: ViewModel.ShowSideView(SideViewKind.Search); return true;
            case Key.S: _ = ViewModel.Editor.SaveAllAsync(); return true;
            // 機能3: 直前に閉じたタブを開き直す（ブラウザのCtrl+Shift+Tと同じ操作感）。
            // AvaloniaEdit・TextBox等の標準操作にCtrl+Shift+Tは無く、アプリ内の他のキーとも
            // 衝突しないことを確認済み（ShortcutsWindow.axaml・本ファイルの既存switch文を
            // 検索して確認。詳細はEditorPaneViewModel.RecentlyClosed.cs参照）。
            case Key.T: _ = ViewModel.Editor.ReopenLastClosedTabAsync(); return true;
            // 機能改善: コマンドパレット。既存のCtrl+Shift+*と衝突しないことを確認済み
            // （このswitch文・全axamlのKeyBindingを検索して確認。ShortcutCatalog.cs参照）。
            case Key.P: ViewModel.ToggleCommandPaletteCommand.Execute(null); return true;
            default: return false;
        }
    }

    private bool HandleCtrlAltShortcut(Key key)
    {
        if (key == Key.Z) // Ctrl+Zから変更（9.5）。Ctrl+Zはエディタのアンドゥへ。
        {
            ViewModel.Graft.UndoCommand.Execute(null);
            return true;
        }
        if (key is >= Key.D1 and <= Key.D9) // 素の1〜9から変更（3.2・9.5）。
        {
            ViewModel.Graft.ProjectPane.SelectByShortcut(key - Key.D0);
            return true;
        }
        return false;
    }

    private bool HandlePlainCtrlUnconditionalShortcut(Key key)
    {
        switch (key)
        {
            case Key.J: ViewModel.ToggleGraftPanelCommand.Execute(null); return true;
            case Key.S: _ = ViewModel.Editor.SaveActiveAsync(); return true;
            // Ctrl+,（設定）は入力欄の中でも効かせる。エディタ・TextBoxの標準操作には無いキー。
            case Key.OemComma: ViewModel.Graft.OpenSettingsCommand.Execute(null); return true;
            case Key.Enter: ViewModel.Graft.ApplyCommand.Execute(null); return true;
            // クイックオープン: AvaloniaEdit標準のキーバインドと衝突しないため、
            // エディタ内フォーカス時も含め常に反応させる（他の素のCtrl+*と同じ扱い）。
            case Key.P: ViewModel.ToggleQuickOpenCommand.Execute(null); return true;
            default: return false;
        }
    }

    /// <summary>クイックオープンが開いている間の上下キー・Enter・Escape。</summary>
    private bool HandleQuickOpenKey(Key key)
    {
        switch (key)
        {
            case Key.Escape: ViewModel.QuickOpen.Close(); return true;
            case Key.Down: ViewModel.QuickOpen.MoveSelection(1); return true;
            case Key.Up: ViewModel.QuickOpen.MoveSelection(-1); return true;
            case Key.Enter: ViewModel.QuickOpen.ConfirmSelection(); return true;
            default: return false;
        }
    }

    /// <summary>コマンドパレットが開いている間の上下キー・Enter・Escape（HandleQuickOpenKeyと同じ操作感）。</summary>
    private bool HandleCommandPaletteKey(Key key)
    {
        switch (key)
        {
            case Key.Escape: ViewModel.CommandPalette.Close(); return true;
            case Key.Down: ViewModel.CommandPalette.MoveSelection(1); return true;
            case Key.Up: ViewModel.CommandPalette.MoveSelection(-1); return true;
            case Key.Enter: ViewModel.CommandPalette.ConfirmSelection(); return true;
            default: return false;
        }
    }

    /// <summary>
    /// テキスト入力欄・エディタのいずれにもフォーカスが無いときだけ届く素のCtrl+*。
    /// V/Z/Hは附録Aのキーマップ移行通知（旧キーが押されたことを1回だけ知らせる）。
    /// </summary>
    private bool HandlePlainCtrlGatedShortcut(KeyEventArgs keyArgs)
    {
        switch (keyArgs.Key)
        {
            // 入力欄の外のCtrl+Vは、ツールバーの「貼り付けて解析」と同じクリップボードの解析にする。
            // 以前は「このキーは変更されました」というモーダルを出していたが、旧版を知らない
            // 利用者には意味が通じない。入力欄・エディタの中のCtrl+Vは通常の貼り付けのまま
            // （inTextInputで先に return する）。
            case Key.V: ViewModel.Graft.PasteAndParseCommand.Execute(null); return true;
            // Ctrl+Z（エクスプローラの削除の取り消しは呼び出し元で先に処理済み）・Ctrl+Y等は何もしない。
            // Ctrl+F/H/G/W/Tab は、アクティブなタブに対して効かせる（EditorPane.TryHandleFromShell）。
            case Key.F or Key.H or Key.G or Key.W or Key.Tab:
                return EditorHost.Child is EditorPane pane && pane.TryHandleFromShell(keyArgs);
            // Ctrl+/: ショートカット一覧を開く。ドキュメントタブを開いたエディタ内では同じキーが
            // 行コメントの切り替え（EditorPane.axaml.cs）に使われているため、ここは
            // テキスト入力欄・エディタの外（inTextInputがfalse）でのみ届く経路にとどめ、
            // 既存の行コメント操作を横取りしないようにする。
            case Key.OemQuestion or Key.Divide: ViewModel.OpenShortcutsCommand.Execute(null); return true;
            default: return false; // F/G/W/Tab/Y/Space等はここでも何もしない。
        }
    }

    /// <summary>
    /// F6: サイドビュー（表示中のもの） → エディタ領域 → ブロック一覧 → 適用ボタンの順に
    /// フォーカスを巡回する。
    /// </summary>
    private void CyclePaneFocus()
    {
        Control? sideViewTarget = ViewModel.SelectedSideView switch
        {
            SideViewKind.Project => ProjectPaneControl.ListBoxElement,
            SideViewKind.History => HistoryPaneControl.ListBoxElement,
            _ => null,
        };

        var targets = new Control?[]
        {
            sideViewTarget,
            EditorHost,
            GraftPanelControl.ListBoxElement,
            GraftPanelControl.DiffHost,
        };

        var current = FocusManager?.GetFocusedElement() as Visual;
        var currentIndex = Array.FindIndex(targets, t => t is not null && IsDescendant(current, t));
        for (var offset = 1; offset <= targets.Length; offset++)
        {
            var candidate = targets[(currentIndex + offset + targets.Length) % targets.Length];
            if (candidate is null) continue;
            // 解析結果が無い間の「適用」のように、隠れている・無効の停留先は飛ばして次へ進む。
            if (!candidate.IsEffectivelyVisible || !candidate.Focus()) continue;
            break;
        }
    }

    private static bool IsTextInput(Visual? element)
    {
        while (element is not null)
        {
            // AvaloniaEditのTextAreaはTextBoxを継承しないため個別に判定する
            // （v2.0のWPF版がTextBoxBaseで拾えていた範囲に相当させるため）。
            if (element is TextBox or TextPresenter or TextArea) return true;
            element = element.GetVisualParent();
        }
        return false;
    }

    private static bool IsDescendant(Visual? element, Visual? ancestor)
    {
        if (ancestor is null) return false;

        while (element is not null)
        {
            if (ReferenceEquals(element, ancestor)) return true;
            element = element.GetVisualParent();
        }
        return false;
    }
}
