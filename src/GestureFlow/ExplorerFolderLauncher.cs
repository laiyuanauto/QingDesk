using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CSharp.RuntimeBinder;

namespace GestureFlow.App;

internal static class ExplorerFolderLauncher
{
    /// <summary>Shell automation stays in one STA and never blocks the UI or mouse hook.</summary>
    public static Task<bool> OpenAsync(string folder, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceWindow = NativeMethods.GetForegroundWindow();
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(OpenAndActivate(folder, sourceWindow, cancellationToken)); }
            catch (OperationCanceledException) { completion.TrySetCanceled(cancellationToken); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true, Name = "GestureFlow Explorer activation" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static bool OpenAndActivate(string folder, nint sourceWindow, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Explorer normally hands this request to an existing process and exits the launcher.
        // Its Process.MainWindowHandle is therefore not the folder window.
        using var process = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal });
        cancellationToken.ThrowIfCancellationRequested();
        object? shell = null;
        object? windows = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
            shell = Activator.CreateInstance(shellType)!;
            windows = ((dynamic)shell).Windows();
            var timer = Stopwatch.StartNew();
            var lastTarget = nint.Zero;
            var activationAttempts = 0;
            while (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = FindFolderWindow(windows, folder);
                cancellationToken.ThrowIfCancellationRequested();
                if (target != 0)
                {
                    if (target != lastTarget) activationAttempts = 0;
                    var foreground = NativeMethods.GetForegroundWindow();
                    if (foreground == target && !NativeMethods.IsIconic(target)) return true;
                    // A slow folder must not pull focus back after the user switches elsewhere.
                    if (foreground != 0 && foreground != sourceWindow && foreground != lastTarget) return false;
                    lastTarget = target;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (NativeMethods.IsIconic(target)) NativeMethods.ShowWindowAsync(target, 9 /* SW_RESTORE */);
                    NativeMethods.SetForegroundWindow(target);
                    activationAttempts++;
                    // Activation is cross-thread and can complete after SetForegroundWindow returns.
                    if (cancellationToken.WaitHandle.WaitOne(80)) cancellationToken.ThrowIfCancellationRequested();
                    if (NativeMethods.GetForegroundWindow() == target && !NativeMethods.IsIconic(target)) return true;
                    // Stop repeated SetForegroundWindow calls when Windows foreground lock denies focus, avoiding 5s taskbar flashing.
                    if (activationAttempts >= 2) return false;
                }
                if (cancellationToken.WaitHandle.WaitOne(100)) cancellationToken.ThrowIfCancellationRequested();
            }
            return false;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or RuntimeBinderException or TypeLoadException)
        {
            // The folder has already been opened; an automation failure is a focus warning, not a launch failure.
            return false;
        }
        finally { ReleaseCom(windows); ReleaseCom(shell); }
    }

    private static nint FindFolderWindow(object windows, string folder)
    {
        var count = (int)((dynamic)windows).Count;
        for (var i = 0; i < count; i++)
        {
            object? window = null;
            object? document = null;
            object? shellFolder = null;
            object? self = null;
            try
            {
                window = ((dynamic)windows).Item(i);
                if (window is null) continue;
                var executable = (string)((dynamic)window).FullName;
                if (!string.Equals(Path.GetFileName(executable), "explorer.exe", StringComparison.OrdinalIgnoreCase)) continue;
                var handle = new nint((long)((dynamic)window).HWND);
                if (handle == 0 || !NativeMethods.IsWindow(handle)) continue;
                var location = (string)((dynamic)window).LocationURL;
                if (FolderPathIdentity.Matches(folder, location)) return handle;
                document = ((dynamic)window).Document;
                shellFolder = ((dynamic)document).Folder;
                self = ((dynamic)shellFolder).Self;
                if (FolderPathIdentity.Matches(folder, (string)((dynamic)self).Path)) return handle;
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException or RuntimeBinderException)
            {
                // A window may close or navigate during enumeration. Retry on the next pass.
            }
            finally { ReleaseCom(self); ReleaseCom(shellFolder); ReleaseCom(document); ReleaseCom(window); }
        }
        return 0;
    }

    private static void ReleaseCom(object? instance)
    {
        if (instance is not null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
    }
}
