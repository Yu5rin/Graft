namespace Graft.Platform;

/// <summary>「新しい版があります」の小窓に出す内容。</summary>
/// <param name="CannotInstallReason">入れ替えられない理由。null なら「今すぐ更新」を出す。</param>
public sealed record UpdateOffer(string CurrentVersion, string NewVersion, string? Notes, string? CannotInstallReason);

public enum UpdateOfferChoice
{
    Later,
    Install,
    OpenPage,
}

/// <summary>「更新しています」の小窓。利用者は閉じられない。<see cref="IDisposable.Dispose"/>で閉じる。</summary>
public interface IUpdateProgressDialog : IDisposable
{
    void Report(double fraction);
}
