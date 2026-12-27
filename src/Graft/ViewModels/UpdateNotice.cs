namespace Graft.ViewModels;

/// <summary>画面下の帯に出す、更新のお知らせ1件。「×」で閉じるまで残す。</summary>
public sealed record UpdateNotice(string Text, bool IsError = false, string? Detail = null);
