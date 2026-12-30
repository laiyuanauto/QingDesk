using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using QingDesk;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;
using QingDesk.Windows;
using Forms = System.Windows.Forms;

internal static class DesktopChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        bool? visible = null;
        var changes = 0;
        var icons = new DesktopIconState(() => visible, next =>
        {
            Interlocked.Increment(ref changes);
            visible = next;
            return true;
        });
        check(!icons.Synchronize(true) && changes == 0, "Missing Explorer desktop requests retry without taking ownership");
        visible = true;
        check(icons.Synchronize(true) && icons.Synchronize(true) && visible == false && changes == 1,
            "Repeated shell notifications hide icons once");
        visible = true;
        check(icons.Synchronize(true) && visible == false && changes == 2,
            "Explorer restart re-applies configured icon visibility");
        Parallel.For(0, 32, _ => icons.Restore());
        check(icons.Synchronize(true) && visible == true && changes == 3,
            "Concurrent shutdown restores icons once and rejects delayed hide requests");
        visible = false;
        var hidden = new DesktopIconState(() => visible, next => { visible = next; return true; });
        check(hidden.Synchronize(true), "Already hidden icons remain owned by the user");
        visible = true;
        hidden.Synchronize(true);
        hidden.Restore();
        check(visible == false, "Explorer restart preserves the original hidden desktop on exit");

        var retry = new DesktopIconState(() => visible, next =>
        {
            if (next && !visible.HasValue) { visible = false; return false; }
            visible = next;
            return true;
        });
        check(retry.Toggle() == true && retry.Toggle() == false, "Manual icon changes track ownership");
        visible = null;
        retry.Restore();
        retry.Restore();
        check(visible == true, "A failed restore is retried during final shutdown");

        const string exe = @"D:\Program Files\QingDesk.exe";
        check(App.IsAutoStartCommand($"\"{exe}\"", exe) && App.IsAutoStartCommand(exe.ToUpperInvariant(), exe)
            && !App.IsAutoStartCommand(@"C:\old\QingDesk.exe", exe) && !App.IsAutoStartCommand(null, exe),
            "Auto-start recognizes only the current executable");

        var path = Path.Combine(root, "recovered.json");
        const string backup = """{"WeatherCity":"无锡","ShowIsland":false,"PinnedApps":[]}""";
        File.WriteAllText(path, "broken");
        File.WriteAllText(path + ".bak", backup);
        var recovered = AppConfig.Load(path);
        check(recovered is { LoadFailed: true, WeatherCity: "无锡", ShowIsland: false, PinnedApps.Count: 0 }
            && !recovered.Save(path) && File.ReadAllText(path) == "broken",
            "Recover the previous configuration without rewriting damaged data at startup");
        recovered.LockWidgets = true;
        check(recovered.Save(path, forceOverwriteAfterLoadFailure: true) && !recovered.LoadFailed
            && File.ReadAllText(path + ".corrupt") == "broken" && File.ReadAllText(path + ".bak") == backup
            && AppConfig.Load(path) is { LockWidgets: true, WeatherCity: "无锡" },
            "Explicit save persists changes and preserves both damaged and healthy versions");

        var directory = Directory.CreateDirectory(Path.Combine(root, "watch")).FullName;
        using var signal = new AutoResetEvent(false);
        using var scanner = new DesktopScanner(directory);
        scanner.Changed += () => signal.Set();
        scanner.OnWatcherError();
        check(signal.WaitOne(TimeSpan.FromSeconds(5)), "Watcher error triggers a debounced full rescan");
        File.WriteAllText(Path.Combine(directory, "new.txt"), "file");
        check(signal.WaitOne(TimeSpan.FromSeconds(5)), "File changes are observed after a watcher restart");
    }

    internal static void View(Action<bool, string> check)
    {
        using var menu = new Forms.ContextMenuStrip();
        var parent = new Forms.ToolStripMenuItem("Parent");
        var child = parent.DropDownItems.Add("Child");
        menu.Items.Add(parent);
        menu.Items.Add(new Forms.ToolStripSeparator());
        App.DisposeMenuItems(menu);
        check(menu.Items.Count == 0 && parent.IsDisposed && child.IsDisposed,
            "Tray menu rebuild releases nested menu items");

        var dock = new DockCapsuleWindow();
        var widget = new RecentFoldersWidget(new AppConfig(), -1000, -1000);
        var closed = 0;
        dock.Closed += (_, _) => closed++;
        widget.Closed += (_, _) => closed++;
        dock.Close();
        widget.Close();
        widget.ClampPosition();
        check(closed == 0 && widget.Left >= System.Windows.SystemParameters.WorkArea.Left
            && widget.Top >= System.Windows.SystemParameters.WorkArea.Top,
            "Resident windows survive accidental closes and widgets remain inside the work area");
        dock.AllowClose = widget.AllowClose = true;
        dock.Close();
        widget.Close();
        check(closed == 2, "Controlled shutdown releases resident windows");
    }
}
