namespace YMusic.Native;

public partial class MainWindow
{
    private readonly AsyncLocal<bool> _shellCommandActive = new();

    internal void ShowExistingWindow()
    {
        if (_closed || _closeCommitInProgress || _fullUninstallCommitting || _startupUpdateRestartRequested
            || Dispatcher.HasShutdownStarted) return;
        if (_expandedFullscreenHost?.Window is { IsVisible: true } fullscreen)
        {
            if (fullscreen.ShowActivated) fullscreen.Activate();
            return;
        }
        if (_shell is not null) _shell.ShowMainWindow();
        else
        {
            if (!IsVisible) Show();
            if (WindowState == System.Windows.WindowState.Minimized) WindowState = System.Windows.WindowState.Normal;
            if (ShowActivated) Activate();
        }
    }

    private async Task HandleShellCommandAsync(ShellAction action)
    {
        var previous = _shellCommandActive.Value;
        _shellCommandActive.Value = true;
        try
        {
            switch (action)
            {
                case ShellAction.PlayPause: await TogglePlaybackAsync(); break;
                case ShellAction.Next: await AdvanceAsync(1, false); break;
                case ShellAction.Previous: await PlayPreviousAsync(); break;
                case ShellAction.ToggleLike: await ToggleCurrentLikeAsync(); break;
            }
        }
        finally { _shellCommandActive.Value = previous; }
    }

    private void UpdateShellState()
    {
        if (_shell is null || _closed) return;
        _shell.Update(_current?.Title ?? "", _current?.Artist ?? "", PlaybackTransportActive,
            NextButton.IsEnabled, PreviousButton.IsEnabled, PlayPauseButton.IsEnabled);
        _shell.UpdateDetails(null, DisplayPosition(_player.Position).TotalSeconds,
            (RestoredPlaybackDuration ?? _player.Duration).TotalSeconds, SeekSlider.IsEnabled,
            _current is { } row && _favoriteTrackIds.Contains(row.Id), PlayerLikeButton.IsEnabled,
            VolumeSlider.Value, $"{_playbackGeneration}:{_current?.RequestId}", _player.SpeedRatio, CanAdvanceVisiblePlaybackPosition,
            coverUri: _current?.CoverUri);
    }
}
