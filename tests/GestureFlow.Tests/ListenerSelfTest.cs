using GestureFlow.App;
using GestureFlow.App.Ring;
using GestureFlow.Core;
using System.Diagnostics;
using System.IO;

internal static class ListenerSelfTest
{
    internal static async Task<int> RunAsync()
    {
        // No synthetic input and no action execution: only register/remove our own disabled hook.
        using var hook = new GlobalMouseHook();
        if (!hook.GetStatus().Registered || hook.Enabled || hook.KeyboardHookInstalled)
            throw new Exception("Expected a registered listener with recognition off and no keyboard hook.");
        if (!hook.DesktopOnly) throw new Exception("Listener started in global mode.");
        hook.DesktopOnly = false;
        if (hook.DesktopOnly) throw new Exception("Global mode was not applied.");
        hook.DesktopOnly = true;
        Console.WriteLine("PASS disabled native mouse hook supports desktop and global scopes without permanent keyboard hook");

        var initial = hook.GetStatus().Restarts;
        hook.SimulateHookLossForTest();
        await WaitForRestarts(initial + 1);
        Console.WriteLine("PASS silently removed native hook recovered by watchdog");

        var recovered = hook.GetStatus().Restarts;
        hook.RequestRestart();
        await WaitForRestarts(recovered + 1);
        Console.WriteLine("PASS manual listener repair reinstalls native hook");

        var beforePauseRestarts = hook.GetStatus().Restarts;
        hook.SetListening(false);
        await WaitForRegistrationState(false);
        hook.SetListening(true);
        await WaitForRegistrationState(true);
        if (hook.GetStatus().Restarts != beforePauseRestarts)
            throw new Exception("Pause/resume unexpectedly inflated listener restart count.");
        Console.WriteLine("PASS pause truly unhooks global listener and resume cleanly re-registers");

        if (hook.KeyboardHookInstalled) throw new Exception("Keyboard hook is installed while idle.");
        hook.SetRingRegion(new RingHitRegion(true, 500, 500, 100 * 100, 250 * 250, 0, false, EscapeDismiss: true));
        await WaitFor(() => hook.KeyboardHookInstalled, "keyboard hook for ring Esc");
        // Pinned mode (EscapeDismiss = false) must NOT keep a global keyboard hook active.
        hook.SetRingRegion(new RingHitRegion(true, 500, 500, 100 * 100, 250 * 250, 0, true, EscapeDismiss: false));
        await WaitFor(() => !hook.KeyboardHookInstalled, "keyboard hook removal when ring is pinned");
        hook.SetRingRegion(RingHitRegion.Inactive);
        await WaitFor(() => !hook.KeyboardHookInstalled, "keyboard hook removal after ring hides");
        Console.WriteLine("PASS keyboard hook absent while idle or pinned, present only for unpinned popup ring");

        var selfPid = (uint)Environment.ProcessId;
        if (WindowInspection.IsProcessHigherIntegrityOrProtected(selfPid))
            throw new Exception("Own process misclassified as higher integrity.");
        var selfExe = Path.GetFileName(Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName);
        if (!WindowInspection.IsProcessExcluded(selfPid, [selfExe]))
            throw new Exception("Process exclusion failed to match current executable: " + selfExe);
        if (WindowInspection.IsProcessExcluded(selfPid, ["nonexistent-app-xyz.exe"]))
            throw new Exception("Process exclusion matched unrelated executable.");
        var dpiScale = WindowInspection.GetDpiScale(0, new NativeMethods.POINT { X = 100, Y = 100 });
        if (dpiScale is < 0.75 or > 5.0)
            throw new Exception("Unexpected DPI scale: " + dpiScale);
        Console.WriteLine("PASS zero-allocation UIPI integrity, process exclusion, and DPI inspection");

        RunOverlaySelfTest();
        Console.WriteLine("PASS per-pixel alpha UpdateLayeredWindow trail overlay render & cleanup");

        RunRingLauncherSelfTest();
        Console.WriteLine("PASS integrated RingLauncher summon, annulus hit-region, backup assets and dismissal");

        Console.WriteLine("8 native Windows integration checks passed");
        return 0;

        async Task WaitFor(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return;
                await Task.Delay(50);
            }
            throw new Exception("Timed out waiting for " + what);
        }

        async Task WaitForRestarts(int expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(7);
            while (DateTime.UtcNow < deadline)
            {
                var status = hook.GetStatus();
                if (status.Registered && status.Restarts >= expected) return;
                await Task.Delay(100);
            }
            throw new Exception("Listener recovery did not complete: " + hook.GetStatus());
        }

        async Task WaitForRegistrationState(bool expectedRegistered)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (hook.GetStatus().Registered == expectedRegistered) return;
                await Task.Delay(50);
            }
            throw new Exception($"Listener Registered did not reach {expectedRegistered}: {hook.GetStatus()}");
        }

        static void RunOverlaySelfTest()
        {
            var done = new ManualResetEventSlim();
            Exception? failure = null;
            var sta = new Thread(() =>
            {
                try
                {
                    using var overlay = new TrailOverlay();
                    _ = overlay.Handle;
                    StrokePoint[] stroke = [new(120, 120), new(220, 130), new(320, 140)];
                    overlay.Draw(stroke);
                    if (!overlay.Visible) throw new Exception("TrailOverlay did not become visible on Draw.");
                    overlay.Finish(stroke, "测试完成", true);
                    if (!overlay.RenderLayered()) throw new Exception("UpdateLayeredWindow returned false.");
                    overlay.Hide();
                    if (overlay.Visible) throw new Exception("TrailOverlay remained visible after Hide.");
                    overlay.Finish(stroke, "快甩完成", true);
                    if (!overlay.Visible) throw new Exception("Fast release without a preview produced no feedback.");
                    overlay.Hide();
                }
                catch (Exception ex) { failure = ex; }
                finally { done.Set(); }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            if (!done.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("TrailOverlay self-test timed out.");
            if (failure is not null) throw failure;
        }

        static void RunRingLauncherSelfTest()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "GestureFlow-ring-test-" + Guid.NewGuid());
            var done = new ManualResetEventSlim();
            Exception? failure = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var service = new RingConfigService(tempDir);
                    var elapsed = Stopwatch.StartNew();
                    RingHitRegion latestRegion = RingHitRegion.Inactive;
                    var ring = new RingWindow(service, region => latestRegion = region);
                    Console.WriteLine($"  Ring constructed in {elapsed.ElapsedMilliseconds} ms");
                    try
                    {
                        ring.ShowRing();
                        Console.WriteLine($"  Ring shown in {elapsed.ElapsedMilliseconds} ms");
                        if (!ring.IsVisible || !latestRegion.Active || !latestRegion.EscapeDismiss)
                            throw new Exception("RingWindow did not publish active hit region on ShowRing.");

                        // Pinning the ring must disable global EscapeDismiss interception.
                        service.Config.PinRing = true;
                        ring.UpdatePinBadge();
                        if (latestRegion.EscapeDismiss || !latestRegion.SuppressDismiss)
                            throw new Exception("Pinned ring still requested global Escape interception.");
                        service.Config.PinRing = false;
                        ring.UpdatePinBadge();

                        var cx = (int)Math.Round(latestRegion.CenterX);
                        var cy = (int)Math.Round(latestRegion.CenterY);
                        var midRadius = (int)Math.Round((Math.Sqrt(latestRegion.InnerRadiusSq) + Math.Sqrt(latestRegion.OuterRadiusSq)) * 0.5);

                        // Point on annulus body is inside; center cutout and far exterior are outside.
                        if (!latestRegion.Contains(cx + midRadius, cy))
                            throw new Exception("Point on ring annulus was not classified as inside.");
                        if (latestRegion.Contains(cx, cy))
                            throw new Exception("Hollow center cutout was misclassified as inside ring.");
                        if (latestRegion.Contains(cx + 1000, cy + 1000))
                            throw new Exception("Far exterior point was misclassified as inside ring.");
                        ring.HideRing(immediate: true);
                        if (ring.IsVisible || latestRegion.Active)
                            throw new Exception("RingWindow remained active after dismissal.");

                        // Transactional slot update & .bak backup recovery check.
                        var slot0 = service.Config.Slots[0];
                        if (!ShellIconExtractor.PopulateSlotFromUrl("https://www.bing.com", slot0, service))
                            throw new Exception("PopulateSlotFromUrl failed.");
                        var firstIcon = service.GetIconFullPath(slot0);
                        if (!File.Exists(firstIcon)) throw new Exception("First slot icon not saved.");
                        if (!service.Save()) throw new Exception("First slot commit failed.");

                        if (!ShellIconExtractor.PopulateSlotFromUrl("https://github.com", slot0, service))
                            throw new Exception("Second PopulateSlotFromUrl failed.");
                        if (!service.Save()) throw new Exception("Second slot commit failed.");
                        if (!File.Exists(service.ConfigFilePath + ".bak") || !File.Exists(firstIcon))
                            throw new Exception("Previous slot icon must be retained for the .bak snapshot.");

                        File.WriteAllText(service.ConfigFilePath, "corrupted-json!");
                        service.Load();
                        if (service.Config.Slots[0].Name != "bing.com" ||
                            service.GetIconFullPath(service.Config.Slots[0]) != firstIcon || !File.Exists(firstIcon) ||
                            Directory.GetFiles(tempDir, "*.unreadable-*").Length == 0)
                            throw new Exception("RingConfigService failed to recover previous snapshot from .bak backup.");

                        Console.WriteLine($"  Ring persistence and recovery checked in {elapsed.ElapsedMilliseconds} ms");
                    }
                    finally
                    {
                        ring.ClosePermanently();
                    }
                }
                catch (Exception ex) { failure = ex; }
                finally { done.Set(); }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            try
            {
                if (!done.Wait(TimeSpan.FromSeconds(45))) throw new TimeoutException("RingLauncher self-test timed out.");
                if (failure is not null) throw failure;
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
