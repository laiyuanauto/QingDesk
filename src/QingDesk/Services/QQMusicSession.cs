using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace QingDesk.Services;

internal enum QQMusicCommand { Previous, Toggle, Next }

internal sealed record QQMusicPlayback(string Title, string Artist, bool IsPlaying, bool CanToggle,
    bool CanPrevious, bool CanNext, ImageSource? Cover);

internal sealed class QQMusicSession
{
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private Manager? _manager;
    private QQMusicPlayback? _last;

    internal static bool IsQQMusic(string? appId) =>
        Path.GetFileName(appId)?.ToUpperInvariant() is "QQMUSIC.EXE" or "QQMUSIC" or "TENCENT.QQMUSIC";

    internal static bool CanToggle(bool playing, bool toggle, bool play, bool pause) =>
        toggle || (playing ? pause : play);

    // Resolve the source again for each command. The system's active player can change at any time.
    private async Task<T> WithSessionAsync<T>(Func<Session, CancellationToken, Task<T>> action, T failure) where T : struct
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = timeout.Token;
        try
        {
            return await Task.Run(async () =>
            {
                // A timed-out synchronous WinRT call may still be running after the caller returns.
                await _sessionGate.WaitAsync(token);
                try
                {
                    var manager = _manager ??= await Manager.RequestAsync().AsTask(token);
                    var session = manager.GetSessions()
                        .Where(s => IsQQMusic(s.SourceAppUserModelId))
                        .OrderByDescending(s => s.GetPlaybackInfo().PlaybackStatus == Status.Playing)
                        .FirstOrDefault();
                    token.ThrowIfCancellationRequested();
                    return session == null ? default : await action(session, token);
                }
                catch
                {
                    _manager = null;
                    throw;
                }
                finally { _sessionGate.Release(); }
            }, token).WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            return failure;
        }
    }

    internal async Task<(QQMusicPlayback? Track, bool Retry)> ReadAsync()
    {
        var previous = _last;
        var result = await WithSessionAsync<(QQMusicPlayback? Track, bool Retry)>(async (session, token) =>
        {
            var info = session.GetPlaybackInfo();
            if (info.PlaybackStatus == Status.Closed) return default;
            var media = await session.TryGetMediaPropertiesAsync().AsTask(token);
            if (string.IsNullOrWhiteSpace(media?.Title)) return default;

            var title = media.Title.Trim();
            var artist = (string.IsNullOrWhiteSpace(media.Artist) ? media.AlbumArtist : media.Artist)?.Trim() ?? "";
            var cover = previous?.Title == title && previous.Artist == artist ? previous.Cover : null;
            cover ??= await ReadCoverAsync(media, token);

            var playing = info.PlaybackStatus == Status.Playing;
            var controls = info.Controls;
            var toggle = CanToggle(playing, controls.IsPlayPauseToggleEnabled, controls.IsPlayEnabled, controls.IsPauseEnabled);
            return (new QQMusicPlayback(title, artist, playing, toggle,
                controls.IsPreviousEnabled, controls.IsNextEnabled, cover), false);
        }, (null, true)).ConfigureAwait(false);
        if (!result.Retry) _last = result.Track;
        return result;
    }

    internal Task<bool> TryCommandAsync(QQMusicCommand command) => WithSessionAsync(async (session, token) =>
    {
        var info = session.GetPlaybackInfo();
        if (info.PlaybackStatus == Status.Closed) return false;
        var controls = info.Controls;
        var playing = info.PlaybackStatus == Status.Playing;
        token.ThrowIfCancellationRequested();
        var request = command switch
        {
            QQMusicCommand.Previous when controls.IsPreviousEnabled => session.TrySkipPreviousAsync(),
            QQMusicCommand.Next when controls.IsNextEnabled => session.TrySkipNextAsync(),
            QQMusicCommand.Toggle when controls.IsPlayPauseToggleEnabled => session.TryTogglePlayPauseAsync(),
            QQMusicCommand.Toggle when playing && controls.IsPauseEnabled => session.TryPauseAsync(),
            QQMusicCommand.Toggle when !playing && controls.IsPlayEnabled => session.TryPlayAsync(),
            _ => null
        };
        return request != null && await request.AsTask(token);
    }, false);

    private static async Task<ImageSource?> ReadCoverAsync(
        GlobalSystemMediaTransportControlsSessionMediaProperties media, CancellationToken token)
    {
        try
        {
            if (media.Thumbnail is not { } thumbnail) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(700));
            using var stream = await thumbnail.OpenReadAsync().AsTask(timeout.Token).WaitAsync(timeout.Token);
            var length = stream.Size;
            if (length is 0 or > 4 * 1024 * 1024) return null;
            using var source = stream.AsStreamForRead();
            var bytes = new byte[length];
            await source.ReadExactlyAsync(bytes, timeout.Token);
            return DecodeCover(bytes);
        }
        catch { return null; }
    }

    internal static BitmapImage DecodeCover(byte[] bytes)
    {
        using var input = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 128;
        image.DecodePixelHeight = 128;
        image.StreamSource = input;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
