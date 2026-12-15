using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace YMusic.Native;

public partial class MainWindow
{
    private CoverAccentController? _coverAccent;

    private void SetPlayerArtwork(TrackRow? track)
    {
        var uri = track?.CoverUri;
        var sameCover = Artwork.GetSourceUri(PlayerCover) == uri;
        Artwork.SetTrackSource(PlayerCover, uri, trackChanged: true);
        if (sameCover) _coverAccent?.TrackChanged();
    }

    private void InitializeDynamicAccent()
    {
        _coverAccent = new CoverAccentController(PlayerCover, Application.Current.Resources, () => _current);
        // InitializeComponent has already resolved some local DynamicResources.
        // Changing Application.Resources before this window is loaded does not
        // invalidate every cached BAML reference; local entries invalidate its
        // entire tree while keeping the same brushes used by the mini player.
        foreach (var (key, brush) in _coverAccent.Brushes) Resources[key] = brush;
        Resources["AccentForegroundBrush"] = Application.Current.Resources["AccentForegroundBrush"];
        Closed += (_, _) => { _coverAccent.Dispose(); _coverAccent = null; };
    }
}

/// <summary>One palette worker and seven shared brushes; no frame timer or new artwork request.</summary>
internal sealed class CoverAccentController : IDisposable
{
    internal static readonly TimeSpan TransitionDuration = TimeSpan.FromSeconds(5);
    private readonly Image _cover;
    private Image? _miniCover;
    private readonly Func<object?> _identity;
    private readonly Func<BitmapSource, CancellationToken, Task<Color?>> _analyze;
    private readonly DependencyPropertyDescriptor _sourceChanged;
    private readonly DependencyPropertyDescriptor _uriChanged;
    private readonly DependencyPropertyDescriptor _loadStatusChanged;
    private readonly Dictionary<string, SolidColorBrush> _brushes = [];
    private readonly Dictionary<string, AnimationClock> _clocks = [];
    private CancellationTokenSource? _pending;
    private long _generation;
    private bool _disposed;
    private bool _fromCover = true;
    private Color _staticColor = CoverPalette.Fallback;
    internal Color TargetColor { get; private set; } = CoverPalette.Fallback;
    internal Task PendingAnalysis { get; private set; } = Task.CompletedTask;
    internal IReadOnlyDictionary<string, SolidColorBrush> Brushes => _brushes;
    internal IReadOnlyDictionary<string, AnimationClock> Clocks => _clocks;

    internal void Configure(bool fromCover, string staticColor)
    {
        _cover.VerifyAccess();
        _fromCover = fromCover;
        _staticColor = PreferencesStore.IsAccentColor(staticColor)
            ? Color.FromRgb(Convert.ToByte(staticColor.Substring(1, 2), 16), Convert.ToByte(staticColor.Substring(3, 2), 16), Convert.ToByte(staticColor.Substring(5, 2), 16))
            : CoverPalette.Fallback;
        OnCoverChanged(_cover, EventArgs.Empty);
    }

    internal CoverAccentController(Image cover, ResourceDictionary resources, Func<object?> identity,
        Func<BitmapSource, CancellationToken, Task<Color?>>? analyze = null)
    {
        _cover = cover; _identity = identity;
        _analyze = analyze ?? ((bitmap, token) => Task.Run(() => { token.ThrowIfCancellationRequested(); return CoverPalette.Extract(bitmap); }, token));
        foreach (var (key, color) in Palette(CoverPalette.Fallback))
        {
            // DynamicResource setters never seal/freeze these privately owned
            // brushes. Stable instances also update code-created player views.
            var brush = new SolidColorBrush(color);
            // ResourceDictionary may freeze even a program-created resource on
            // first lookup. A completed, held colour clock makes CanFreeze false
            // without a running frame animation or a cloned brush per control.
            HoldMutable(brush, color);
            _brushes.Add(key, brush); resources[key] = brush;
        }
        resources["AccentForegroundBrush"] = new SolidColorBrush(CoverPalette.Ink);
        _sourceChanged = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
        _uriChanged = DependencyPropertyDescriptor.FromProperty(Artwork.SourceUriProperty, typeof(Image));
        _loadStatusChanged = DependencyPropertyDescriptor.FromProperty(Artwork.LoadStatusProperty, typeof(Image));
        Observe(cover, true);
        ThemeManager.Changed += OnThemeChanged;
        OnCoverChanged(cover, EventArgs.Empty);
    }

    internal void SetMiniCover(Image? cover)
    {
        _cover.VerifyAccess();
        if (_disposed || ReferenceEquals(_miniCover, cover)) return;
        if (_miniCover is not null) Observe(_miniCover, false);
        _miniCover = cover;
        if (cover is not null) Observe(cover, true);
        OnCoverChanged(null, EventArgs.Empty);
    }

    internal void TrackChanged()
    {
        if (_pending is not null) OnCoverChanged(null, EventArgs.Empty);
    }

    private void Observe(Image image, bool add)
    {
        if (add)
        {
            _sourceChanged.AddValueChanged(image, OnCoverChanged);
            _uriChanged.AddValueChanged(image, OnCoverChanged);
            _loadStatusChanged.AddValueChanged(image, OnCoverChanged);
            image.IsVisibleChanged += OnCoverVisibilityChanged;
        }
        else
        {
            _sourceChanged.RemoveValueChanged(image, OnCoverChanged);
            _uriChanged.RemoveValueChanged(image, OnCoverChanged);
            _loadStatusChanged.RemoveValueChanged(image, OnCoverChanged);
            image.IsVisibleChanged -= OnCoverVisibilityChanged;
        }
    }

    private Image CoverForAccent() => !_cover.IsVisible && _miniCover is { IsVisible: true } mini
        && Artwork.GetSourceUri(mini) == Artwork.GetSourceUri(_cover) ? mini : _cover;

    private void OnCoverVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
        => OnCoverChanged(sender, EventArgs.Empty);

    private void OnCoverChanged(object? sender, EventArgs args)
    {
        if (_disposed) return;
        var cover = CoverForAccent();
        if (sender is Image changed && ReferenceEquals(changed, _miniCover) && !ReferenceEquals(changed, cover)) return;
        _generation++; _pending?.Cancel(); _pending = null;
        var source = cover.Source as BitmapSource;
        // Artwork clears Source while the next cover loads (including a cached
        // previous track). Keep the visible palette until that request finishes.
        if (_fromCover && Artwork.GetLoadStatus(cover) == ArtworkLoadStatus.Loading)
        { PendingAnalysis = Task.CompletedTask; return; }
        // Real covers are already frozen and small. A non-frozen foreign image
        // is deliberately ignored rather than touching its dispatcher in a worker.
        if (!_fromCover || source is null || !source.IsFrozen) { Retarget(_staticColor); PendingAnalysis = Task.CompletedTask; return; }
        var cancellation = new CancellationTokenSource(); _pending = cancellation;
        PendingAnalysis = AnalyzeAsync(cover, source, _identity(), Artwork.GetSourceUri(cover), _generation, cancellation);
    }

    private async Task AnalyzeAsync(Image cover, BitmapSource source, object? identity, string? uri, long generation,
        CancellationTokenSource cancellation)
    {
        bool IsCurrent() => !_disposed && !cancellation.IsCancellationRequested && generation == _generation
            && ReferenceEquals(CoverForAccent(), cover) && ReferenceEquals(cover.Source, source)
            && ReferenceEquals(_identity(), identity) && Artwork.GetSourceUri(cover) == uri;
        try
        {
            var color = await _analyze(source, cancellation.Token);
            if (IsCurrent()) Retarget(color ?? _staticColor);
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or ArgumentException or NotSupportedException or System.IO.IOException)
        {
            if (IsCurrent()) Retarget(_staticColor);
        }
        finally
        {
            if (ReferenceEquals(_pending, cancellation)) _pending = null;
            cancellation.Dispose();
        }
    }

    internal void Retarget(Color color)
    {
        _cover.VerifyAccess();
        if (_disposed) return;
        color = CoverPalette.Readable(color);
        if (TargetColor == color) return;
        TargetColor = color;
        ApplyPalette(color, animate: true);
    }

    private void OnThemeChanged(object? sender, EventArgs args)
    {
        if (_disposed) return;
        _cover.VerifyAccess();
        // Keep the original cover's clock and deadline. Only the three colours
        // whose contrast depends on the page theme need new companion clocks.
        var currentColor = _brushes["AccentBrush"].Color;
        var remaining = TimeSpan.Zero;
        if (_clocks.TryGetValue("AccentBrush", out var primary) && primary.CurrentState == ClockState.Active
            && primary.CurrentTime is { } elapsed && elapsed < TransitionDuration)
            remaining = TransitionDuration - elapsed;
        var currentPalette = Palette(currentColor).ToDictionary(pair => pair.Key, pair => pair.Color);
        foreach (var (key, target) in Palette(TargetColor))
        {
            if (key is not ("AccentTextBrush" or "AccentSoftBrush" or "AccentSelectionBrush")) continue;
            var brush = _brushes[key];
            var from = currentPalette[key];
            brush.Color = target;
            if (_clocks.Remove(key, out var previous)) previous.Controller?.Stop();
            if (remaining <= TimeSpan.Zero || !SystemParameters.ClientAreaAnimation || from == target)
            { HoldMutable(brush, target); continue; }
            StartTransition(key, brush, from, target, remaining);
        }
    }

    private void ApplyPalette(Color color, bool animate)
    {
        foreach (var (key, target) in Palette(color))
        {
            var brush = _brushes[key]; var current = brush.Color;
            brush.Color = target;
            // Explicit user-requested five-second colour fade is independent
            // of render tier; Windows' reduced-animation preference still wins.
            if (!animate || !SystemParameters.ClientAreaAnimation || current == target)
            { HoldMutable(brush, target); _clocks.Remove(key); continue; }
            StartTransition(key, brush, current, target, TransitionDuration);
        }
    }

    private void StartTransition(string key, SolidColorBrush brush, Color from, Color to, TimeSpan duration)
    {
        var animation = new ColorAnimation(from, to, new Duration(duration)) { FillBehavior = FillBehavior.Stop };
        var clock = (AnimationClock)animation.CreateClock(true);
        _clocks[key] = clock;
        brush.ApplyAnimationClock(SolidColorBrush.ColorProperty, clock, HandoffBehavior.SnapshotAndReplace);
        // Theme changes can arrive before the first render tick. The primary
        // clock must already have a start time for its companions to follow.
        clock.Controller!.Begin();
        clock.Controller.SeekAlignedToLastTick(TimeSpan.Zero, TimeSeekOrigin.BeginTime);
    }

    private static IEnumerable<(string Key, Color Color)> Palette(Color color)
    {
        yield return ("AccentBrush", color);
        yield return ("AccentTextBrush", ThemeManager.ReadableAccent(color));
        yield return ("AccentHoverBrush", CoverPalette.Mix(color, Colors.White, .20));
        yield return ("AccentFocusBrush", CoverPalette.Mix(color, Colors.White, .58));
        var background = ThemeManager.IsLight ? Color.FromRgb(245, 246, 248) : Color.FromRgb(16, 17, 20);
        yield return ("AccentSoftBrush", CoverPalette.Mix(background, color, .12));
        yield return ("AccentSelectionBrush", CoverPalette.Mix(background, color, .20));
        yield return ("AccentTextSelectionBrush", Color.FromArgb(110, color.R, color.G, color.B));
    }

    private static void HoldMutable(SolidColorBrush brush, Color color)
    {
        var clock = (AnimationClock)new ColorAnimation(color, color, new Duration(TimeSpan.Zero))
            { FillBehavior = FillBehavior.HoldEnd }.CreateClock(true);
        brush.ApplyAnimationClock(SolidColorBrush.ColorProperty, clock, HandoffBehavior.SnapshotAndReplace);
        clock.Controller!.Begin();
        clock.Controller.SeekAlignedToLastTick(TimeSpan.Zero, TimeSeekOrigin.BeginTime);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _generation++; _pending?.Cancel(); _pending = null;
        Observe(_cover, false);
        if (_miniCover is not null) Observe(_miniCover, false);
        ThemeManager.Changed -= OnThemeChanged;
        foreach (var brush in _brushes.Values)
        { var current = brush.Color; brush.Color = current; brush.ApplyAnimationClock(SolidColorBrush.ColorProperty, null); }
        _clocks.Clear();
    }
}
