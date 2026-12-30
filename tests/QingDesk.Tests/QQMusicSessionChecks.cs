using System;
using QingDesk.Services;
using QingDesk.Windows;
using System.Windows;

internal static class QQMusicSessionChecks
{
    internal static void View(IslandWindow window, DateTimeOffset now, Action<bool, string> check)
    {
        var song = new QQMusicPlayback("Title", "Singer", true, true, false, true, null);
        window.UpdateMusic(song, false, now);
        window.MusicCommandCompleted(false, now);
        window.UpdateMusic(song, false, now.AddSeconds(1));
        window.Render(now.AddSeconds(1));
        check(window.Artist.Text.Contains("暂时无法控制"), "Music command errors survive unrelated renders");
        window.Render(now.AddSeconds(4));
        check(window.Artist.Text.Contains("Singer"), "Music command errors expire without a track change");
        window.UpdateMusic(null, true, now.AddSeconds(5));
        check(window.Music.Visibility == Visibility.Visible, "A transient media error retains the previous track");
        window.UpdateMusic(null, false, now.AddSeconds(6));
        check(window.Music.Visibility == Visibility.Collapsed, "A confirmed missing media session hides the player");
    }

    internal static bool Run()
    {
        if (!QQMusicSession.IsQQMusic(@"C:\Tencent\QQMusic\QQMusic.exe") ||
            !QQMusicSession.IsQQMusic("qqmusic.exe") ||
            !QQMusicSession.IsQQMusic("Tencent.QQMusic") ||
            QQMusicSession.IsQQMusic("QQMusicHelper.exe") ||
            QQMusicSession.IsQQMusic(@"C:\QQMusic\chrome.exe") ||
            QQMusicSession.IsQQMusic(null)) return false;

        if (!QQMusicSession.CanToggle(true, false, false, true) ||
            !QQMusicSession.CanToggle(false, false, true, false) ||
            !QQMusicSession.CanToggle(false, true, false, false) ||
            QQMusicSession.CanToggle(true, false, true, false) ||
            QQMusicSession.CanToggle(false, false, false, true)) return false;

        var cover = QQMusicSession.DecodeCover(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        return cover.IsFrozen && cover.PixelWidth == 128 && cover.PixelHeight == 128;
    }
}
