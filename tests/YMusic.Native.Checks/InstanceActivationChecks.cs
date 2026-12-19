using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using YMusic.Native;

internal static partial class Program
{
    private static string ActivationName(Guid id) => $"Yamuse.Checks.Activation.{id:N}";

    private static int ActivationChild(string[] args)
    {
        if (args.Length != 1 || !Guid.TryParseExact(args[0], "N", out var id)) return 2;
        var name = ActivationName(id);
        var requested = false;
        using var lease = App.TryBeginNormalStartup(() => throw new InvalidOperationException("secondary read the profile"),
            () => requested = InstanceActivation.Request(name), @"Local\" + name, @"Global\" + name);
        return lease is null && requested ? 0 : 1;
    }

    private static async Task CheckInstanceActivation()
    {
        await Run("Activation: second process restores the existing tray window and preserves playback and selection", ActivationFromTray);
        await Run("Activation: real decoder and paused or playing state survive repeated tray activation", ActivationPlaying);
        await Run("Activation: visible fullscreen playback keeps its native host on relaunch", ActivationFullscreen);
        await Run("Activation: clicks before startup and during a busy dispatcher coalesce without blocking", ActivationWhileBusy);
        await Run("Activation: unsupported, abandoned and missing requests leave admission and the listener intact", ActivationIsolation);
        await Run("Activation: closing and disposed windows ignore pending requests", ActivationClosed);
        await Run("Activation: immediate restart owns the endpoint even after an idle client", ActivationRebind);
    }

    private static async Task ActivationRebind()
    {
        var name = ActivationName(Guid.NewGuid());
        for (var i = 0; i < 40; i++)
        {
            using var listener = InstanceActivation.TryListen(name);
            Assert(listener is not null, "a previous lifetime still owned the activation pipe");
            if (i % 4 == 1)
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await client.ConnectAsync(2000);
                listener!.Dispose();
            }
            else if (i % 4 == 3)
                Assert(await Task.Run(() => InstanceActivation.Request(name)), "restarted listener did not accept activation");
        }
    }

    private static async Task ActivationFullscreen()
    {
        using var f = new Fr0317Fixture("activation");
        Frp040Native(f);
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        var host = Fh040Window(f.Window);
        var handle = new WindowInteropHelper(host).Handle;
        var count = Application.Current.Windows.Count;
        var name = ActivationName(Guid.NewGuid());
        using var listener = InstanceActivation.TryListen(name)!;
        listener.Attach(f.Window);
        Assert(await Task.Run(() => InstanceActivation.Request(name)), "fullscreen request failed");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert(handle != 0 && host.IsVisible && ReferenceEquals(host, Fh040Window(f.Window))
            && handle == new WindowInteropHelper(host).Handle && count == Application.Current.Windows.Count,
            "activation replaced the fullscreen host");
    }

    private static async Task ActivationPlaying()
    {
        var name = ActivationName(Guid.NewGuid());
        using var listener = InstanceActivation.TryListen(name)!;
        using var fixture = new PreloadIntegrationFixture("activation-playing", signedIn: false);
        var window = fixture.Window;
        SaField<DesktopShell?>(window, "_shell")?.Dispose();
        using var shell = new DesktopShell(window, _ => true) { MinimizeToTray = true };
        FcSet(window, "_shell", shell);
        listener.Attach(window);
        await fixture.Play(fixture.Local("current"), fixture.Local("prepared"));
        await PreloadAwaitPrepared(window);
        var decoder = PreloadSlot(fixture.Player, "_current");
        var prepared = PreloadSlot(fixture.Player, "_prepared");
        var handle = new WindowInteropHelper(window).Handle;
        shell.ShowMiniPlayer();
        var mini = MiniShellWindow(shell);
        Assert(decoder is not null && prepared is not null && fixture.Player.IsPlaying, "local stream fixture did not start");
        foreach (var playing in new[] { true, false })
        {
            if (!playing) await Call(window, "TogglePlaybackAsync");
            var position = fixture.Player.Position;
            window.Close();
            Assert(!window.IsVisible && await Task.Run(() => InstanceActivation.Request(name)), "hidden player did not accept a click");
            await FcUntil(() => window.IsVisible);
            Assert(new WindowInteropHelper(window).Handle == handle && fixture.Queue.CurrentOccurrenceToken == fixture.FirstOccurrence
                && fixture.Player.IsPlaying == playing && ReferenceEquals(decoder, PreloadSlot(fixture.Player, "_current"))
                && ReferenceEquals(prepared, PreloadSlot(fixture.Player, "_prepared")) && fixture.Player.Position >= position
                && mini is { IsVisible: true } && ReferenceEquals(mini, MiniShellWindow(shell))
                && fixture.ResolveCalls == 0 && fixture.MediaCalls == 0, "tray activation changed transport, mini player, source or cursor");
        }
    }

    private static async Task ActivationFromTray()
    {
        var id = Guid.NewGuid();
        var name = ActivationName(id);
        using var first = App.TryBeginNormalStartup(() => false, () => throw new InvalidOperationException("fixture mutex collision"),
            @"Local\" + name, @"Global\" + name);
        using var listener = InstanceActivation.TryListen(name);
        Assert(first is not null && listener is not null, "could not establish test instance");
        using var fixture = await FcFixture.Create("activation-tray", 0);
        var window = fixture.Window;
        SaField<DesktopShell?>(window, "_shell")?.Dispose();
        using var shell = new DesktopShell(window, _ => true) { MinimizeToTray = true };
        FcSet(window, "_shell", shell);
        listener!.Attach(window);
        var row = FcRow(13);
        var queue = SaField<PlaybackQueue>(window, "_playbackQueue");
        queue.SetItemsAt([row, FcRow(42), row], 2);
        FcSet(window, "_current", row);
        PaInvoke(window, "ShowQueue");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var handle = new WindowInteropHelper(window).Handle;
        var version = queue.Version;
        var occurrence = queue.CurrentOccurrenceToken;
        var count = Application.Current.Windows.Count;
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        Assert(!closed && !window.IsVisible && shell.IsAvailable, "fixture did not hide in the tray");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--activation-child");
        start.ArgumentList.Add(id.ToString("N"));
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert(child.ExitCode == 0, "launcher did not hand off activation");
        await FcUntil(() => window.IsVisible);
        Assert(handle != 0 && new WindowInteropHelper(window).Handle == handle && Application.Current.Windows.Count == count
            && !closed && shell.MinimizeToTray && SaField<string>(window, "_section") == "queue"
            && queue.Version == version && queue.CurrentOccurrenceToken == occurrence && fixture.List.SelectedIndex == 2
            && ReferenceEquals(SaField<TrackRow>(window, "_current"), row) && !fixture.Player.HasSource,
            "activation replaced the original window or changed queue, cursor, selection or playback");
        window.WindowState = WindowState.Maximized;
        window.WindowState = WindowState.Minimized;
        Assert(await Task.Run(() => InstanceActivation.Request(name)), "minimized activation failed");
        await FcUntil(() => window.WindowState != WindowState.Minimized);
        Assert(window.WindowState == WindowState.Maximized && window.IsVisible, "restore lost maximized state");
        window.Close();
        Assert(!closed && !window.IsVisible, "activation changed the tray preference");
        shell.RequestExit();
        Assert(closed, "real exit intercepted by the listener");
    }

    private static async Task ActivationWhileBusy()
    {
        var name = ActivationName(Guid.NewGuid());
        using var listener = InstanceActivation.TryListen(name)!;
        Assert(await Task.Run(() => InstanceActivation.Request(name)), "early click was dropped");
        using var f = await FcFixture.Create("activation-busy", 0);
        var w = f.Window;
        w.Hide();
        listener.Attach(w);
        await FcUntil(() => w.IsVisible);
        w.Hide();
        var visible = 0;
        w.IsVisibleChanged += (_, _) => { if (w.IsVisible) visible++; };
        // Hold this dispatcher callback until all short-lived launchers have their acknowledgement.
        var clients = Enumerable.Range(0, 6).Select(_ => Task.Run(() => InstanceActivation.Request(name, 3500))).ToArray();
        Assert(Task.WaitAll(clients, TimeSpan.FromSeconds(5)) && clients.All(c => c.Result) && !w.IsVisible,
            "activation waited for a busy dispatcher");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert(w.IsVisible && visible == 1, "a burst did not reveal the existing window once");
        Assert(await Task.Run(() => InstanceActivation.Request(name)), "visible activation failed");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert(w.IsVisible && visible == 1, "visible activation toggled or recreated the window");
    }

    private static async Task ActivationIsolation()
    {
        var name = ActivationName(Guid.NewGuid());
        using var listener = InstanceActivation.TryListen(name)!;
        using var f = await FcFixture.Create("activation-isolation", 0);
        var w = f.Window;
        listener.Attach(w);
        w.Hide();
        Assert(!await Task.Run(() => InstanceActivation.Request(ActivationName(Guid.NewGuid()), 100)), "an absent listener accepted a request");
        foreach (var incorrect in new[] { false, true })
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(2000);
            if (incorrect) await client.WriteAsync(new byte[] { 0xff }.AsMemory());
        }
        await Task.Delay(100);
        Assert(!w.IsVisible, "a disconnected or malformed client activated the window");
        Assert(await Task.Run(() => InstanceActivation.Request(name)), "listener stopped after a dropped connection");
        await FcUntil(() => w.IsVisible);
    }

    private static async Task ActivationClosed()
    {
        var name = ActivationName(Guid.NewGuid());
        using var listener = InstanceActivation.TryListen(name)!;
        using var f = await FcFixture.Create("activation-exit", 0);
        f.Window.Hide();
        FcSet(f.Window, "_closeCommitInProgress", true);
        listener.Attach(f.Window);
        Assert(await Task.Run(() => InstanceActivation.Request(name)), "closing click did not reach the listener");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert(!f.Window.IsVisible, "activation interrupted exit");
        FcSet(f.Window, "_closeCommitInProgress", false);
        f.Window.Close();
        f.Window.ShowExistingWindow();
        listener.Dispose();
        var stopped = (Task)typeof(InstanceActivation).GetField("_server",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(listener)!;
        await stopped.WaitAsync(TimeSpan.FromSeconds(2));
        Assert(!await Task.Run(() => InstanceActivation.Request(name, 100)) && !f.Window.IsVisible,
            "listener outlived the instance");
    }
}
