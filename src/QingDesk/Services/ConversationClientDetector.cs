using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QingDesk.Services;

internal static class ConversationClientDetector
{
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    internal static string OrcaExe => Path.Combine(Local, "Programs", "orca", "Orca.exe");
    internal static bool HasOrca() => File.Exists(OrcaExe) || HasProtocolHandler("orca");

    internal static (bool Antigravity, bool Codex) Detect()
    {
        try { return Detect(HasProtocolHandler, File.Exists, CommandDirectories()); }
        catch { return default; }
    }

    internal static (bool Antigravity, bool Codex) Detect(
        Func<string, bool> hasProtocol, Func<string, bool> exists, IEnumerable<string> commandDirs)
    {
        bool Installed(string name) =>
            exists(Path.Combine(Local, "Programs", name, name + ".exe")) ||
            exists(Path.Combine(Programs, name, name + ".exe"));

        bool antigravity = hasProtocol("antigravity") || Installed("Antigravity");
        bool codex = hasProtocol("codex") || Installed("Codex");

        // A database may outlive an uninstall. CLI-only installs need both a runtime and local data.
        bool checkAgy = !antigravity && exists(ConversationService.DefaultAntigravityDbPath);
        bool checkCodex = !codex && exists(ConversationService.DefaultCodexDbPath);
        if (!checkAgy && !checkCodex) return (antigravity, codex);
        foreach (var dir in commandDirs)
        {
            if (checkAgy && exists(Path.Combine(dir, "agy.exe"))) antigravity = true;
            if (checkCodex && (exists(Path.Combine(dir, "codex.exe")) || exists(Path.Combine(dir, "codex.cmd"))))
                codex = true;
            if ((!checkAgy || antigravity) && (!checkCodex || codex)) break;
        }
        return (antigravity, codex);
    }

    private static IEnumerable<string> CommandDirectories()
    {
        yield return Path.Combine(Local, "agy", "bin");
        yield return Path.Combine(Roaming, "npm");
        var runtimes = Path.Combine(Roaming, "orca", "agent-runtimes", "codex");
        if (File.Exists(Path.Combine(Local, "Programs", "orca", "Orca.exe")) && Directory.Exists(runtimes))
        {
            string[] versions = [];
            try { versions = Directory.GetDirectories(runtimes); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            foreach (var version in versions) yield return Path.Combine(version, "bin");
        }

        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            var dir = entry.Trim().Trim('"');
            if (Path.IsPathFullyQualified(dir) && !dir.StartsWith(@"\\"))
                yield return dir;
        }
    }

    internal static bool HasProtocolHandler(string scheme)
    {
        try
        {
            const uint isProtocol = 0x1000, executable = 2, progId = 20;
            var buffer = new StringBuilder(4096);
            uint length = (uint)buffer.Capacity;
            if (AssocQueryStringW(isProtocol, executable, scheme, null, buffer, ref length) == 0)
                return File.Exists(buffer.ToString());

            // Windows Store handlers (including Codex) expose an AppX ProgID instead of a shell command.
            length = (uint)buffer.Capacity;
            return AssocQueryStringW(isProtocol, progId, scheme, null, buffer, ref length) == 0 &&
                   buffer.ToString().StartsWith("AppX", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint query, string association,
        string? extra, [Out] StringBuilder result, ref uint length);
}
