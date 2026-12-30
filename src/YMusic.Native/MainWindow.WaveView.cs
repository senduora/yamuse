using System.Windows;
using System.Windows.Media;

namespace YMusic.Native;

public partial class MainWindow
{
    private TrackRow? _waveHeroTrack;

    private async Task OpenWaveAsync(WaveMode mode)
    {
        if (_session is null) { SetStatus("Войдите в Яндекс, чтобы запустить персональную волну."); return; }
        SelectWaveView(mode, null);
        await StartWaveViewAsync(false);
    }

    private async void CollectionWave_Click(object sender, RoutedEventArgs e) => await OpenWaveAsync(WaveMode.Collection);
    private async void NewWave_Click(object sender, RoutedEventArgs e) => await StartWaveViewAsync(true);
    private async void WavePlay_Click(object sender, RoutedEventArgs e)
    {
        if (_waveStarting) return;
        if (_current is not null && IsWaveTrackInView(_current) && IsCurrentWaveView && _queue.Any(row => ReferenceEquals(row, _current)))
        { await TogglePlaybackAsync(); return; }
        if (IsCurrentWaveView && _waveTracks.Count > 0) await StartWavePlaybackAsync(_waveBatch);
        else await StartWaveViewAsync(true);
    }

    private void UpdateMainContentVisibility()
    {
        SettingsPanel.Visibility = _settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        LyricsPanel.Visibility = !_settingsOpen && _lyricsOpen ? Visibility.Visible : Visibility.Collapsed;
        var browseVisible = !_settingsOpen && !_lyricsOpen;
        WavePanel.Visibility = browseVisible && _section == "wave" ? Visibility.Visible : Visibility.Collapsed;
        HomePanel.Visibility = browseVisible && _section == "home" ? Visibility.Visible : Visibility.Collapsed;
        ArtistPanel.Visibility = browseVisible && _section == "artist-detail" ? Visibility.Visible : Visibility.Collapsed;
        ContentGrid.Visibility = browseVisible && _section is not ("wave" or "home" or "artist-detail") ? Visibility.Visible : Visibility.Collapsed;
        var downloads = _section == "download-center";
        DownloadCenterPanel.Visibility = browseVisible && downloads ? Visibility.Visible : Visibility.Collapsed;
        UpdateLoginHintVisibility();
        if (downloads)
        {
            TracksList.Visibility = CatalogList.Visibility = EmptyState.Visibility = Visibility.Collapsed;
            CatalogSearchPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            TracksList.Visibility = _catalogShowing ? Visibility.Collapsed : Visibility.Visible;
            CatalogList.Visibility = _catalogShowing ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdateWavePresentation()
    {
        UpdateAlbumWaveButton();
        if (WavePanel is null) return;
        var collection = _waveViewMode == WaveMode.Collection;
        var byTrack = _waveViewMode == WaveMode.Track;
        var byAlbum = _waveViewMode == WaveMode.Album;
        if (WaveFallbackGlyph is not null) WaveFallbackGlyph.Data = (Geometry)FindResource(collection ? "CollectionWaveGeometry" : "MenuWaveGeometry");
        WaveHeading.Text = WaveViewTitle;
        WaveModeCaption.Text = byTrack ? "По треку «" + _waveSeedTrack?.Title + "»" : byAlbum ? "По альбому «" + _waveSeedAlbum?.Title + "»" : collection ? "Ваша коллекция задаёт настроение" : "Музыка, которая подходит именно вам";
        WaveModeCaption.ToolTip = WaveModeCaption.Text;
        var ownWave = IsCurrentWaveView;
        TrackRow? track = null;
        if (ownWave)
        {
            if (_current is not null && IsWaveTrackInView(_current)) track = _current;
            else if (AvoidWaveRepeats(_waveViewMode)) track = _waveTracks.FirstOrDefault(row => !_playedWaveIds.Contains(WaveTrackId(row)));
            else track = _waveTracks.FirstOrDefault();
        }
        WaveTrackTitle.Text = track?.Title ?? (_waveStarting ? "Подбираем музыку…" : "Откройте свою музыку заново");
        WaveTrackArtist.Text = track?.Artist ?? (byTrack ? _waveSeedTrack?.Artist : byAlbum ? _waveSeedAlbum?.Subtitle : collection ? "Любимые треки и близкая вам музыка" : "Персональные рекомендации Яндекса");
        if (!ReferenceEquals(track, _waveHeroTrack))
        {
            _waveHeroTrack = track;
            Artwork.SetSourceUri(WaveCover, track?.CoverUri);
            Motion.Enter(WaveCover, 3);
            Motion.Enter(WaveTrackTitle, 3);
        }
        var playingThis = ownWave && ReferenceEquals(track, _current) && _player.HasSource;
        WavePlayButton.Content = _waveStarting ? "Подбираем музыку…" : playingThis && PlaybackTransportActive ? "Ⅱ  Пауза" : "▶  Слушать волну";
        WavePlayButton.IsEnabled = _session is not null && !_waveStarting && !_loadingStream;
        WaveNextButton.IsEnabled = playingThis && NextButton.IsEnabled;
    }
}
