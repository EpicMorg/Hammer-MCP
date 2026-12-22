using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using HammerShell.Client;

namespace HammerMcp.Shell;

/// <summary>A running editor process: exe, its shell window (if any), main window and the open map from the title.</summary>
[SupportedOSPlatform("windows")]
public sealed record HammerProcess(int ProcessId, string Name, string ExePath, nint ShellWindow, nint MainWindow, IReadOnlyList<string> WindowTitles)
{
    /// <summary>Process names of known editors (without .exe), used besides shell-window owners.</summary>
    private static readonly HashSet<string> EditorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "hammer", "hammerplusplus", "level_editor", "wc", "jack", "jackhammer", "Sledge.Editor",
    };

    /// <summary>Source 2 games whose Workshop Tools run Hammer inside the game process (game/bin/win64/tools/hammer.dll).</summary>
    private static readonly HashSet<string> Source2Games = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs2", "dota2", "hlvr", "project8", "deadlock",
    };

    public bool HasShellChannel => ShellWindow != 0;

    /// <summary>A Source 2 game process with Workshop Tools Hammer (game/bin/win64/tools/hammer.dll): no shell channel, no Win32 menus.</summary>
    public bool IsSource2 => Path.GetDirectoryName(ExePath) is { } dir && File.Exists(Path.Combine(dir, "tools", "hammer.dll"));

    /// <summary>Exe name is one of the known map editors (Hammer, Hammer++, Worldcraft, J.A.C.K., Sledge).</summary>
    public bool IsKnownEditorName => IsEditorName(Name);

    /// <summary>A known editor name, or a renamed copy such as hammer34 / hammer_3.5 / worldcraft16 (not this app).</summary>
    public static bool IsEditorName(string name) =>
        EditorNames.Contains(name)
        || ((name.StartsWith("hammer", StringComparison.OrdinalIgnoreCase) || name.StartsWith("worldcraft", StringComparison.OrdinalIgnoreCase))
            && !name.StartsWith("hammer-mcp", StringComparison.OrdinalIgnoreCase));

    /// <summary>Stock Source 1 Hammer or Hammer++ as a standalone exe, decided by the editor DLL it has loaded, never by
    /// the exe name: GoldSrc Valve Hammer 3.4 / 3.5 is also "hammer.exe", and the same menu ids do other things there
    /// (32900 is "Export to .MAP"). Renamed copies are recognised the same way.</summary>
    internal bool TryGetStandaloneSource1(out bool hammerPlusPlus)
    {
        hammerPlusPlus = false;
        if (IsSource2)
            return false;

        // Include WOW64 modules when MCP is x64 and the editor is x86.
        // Inspect loaded modules: stock Hammer and Hammer++ can share the same install.
        const uint modules = 0x08, modules32 = 0x10;
        using var snapshot = CreateToolhelp32Snapshot(modules | modules32, (uint)ProcessId);
        if (snapshot.IsInvalid)
            return false;
        var entry = new ModuleEntry { Size = (uint)Marshal.SizeOf<ModuleEntry>() };
        if (!Module32First(snapshot, ref entry))
            return false;
        do
        {
            if (string.Equals(entry.Name, "hammerplusplus_dll.dll", StringComparison.OrdinalIgnoreCase))
                return hammerPlusPlus = true;
            if (string.Equals(entry.Name, "hammer_dll.dll", StringComparison.OrdinalIgnoreCase))
                return true;
        } while (Module32Next(snapshot, ref entry));
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ModuleEntry
    {
        public uint Size, ModuleId, ProcessId, GlobalUsage, ProcessUsage;
        public nint BaseAddress;
        public uint BaseSize;
        public nint Module;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Module32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Module32First(SafeFileHandle snapshot, ref ModuleEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Module32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Module32Next(SafeFileHandle snapshot, ref ModuleEntry entry);

    /// <summary>Map path from a title like "Hammer++ - 64 Bit - [B:\...\map.vmf - Textured Shaded]".</summary>
    /// <remarks>Source 2 Hammer shows only the file name; it is looked up in the install's content tree.
    /// When the title has no map, Source 2 is asked through its developer console (hammer_map_files).
    /// GoldSrc Hammer 3.x also shows only the file name: the full path comes from the command line (a map opened by
    /// double click) or from the game configs' map folders.</remarks>
    public string? OpenMapPath =>
        WindowTitles.Select(HammerWindowTitle.ParseMapPath).FirstOrDefault(p => p is not null) is { } map
            ? Path.IsPathRooted(map) ? map
                : FromCommandLine(map) ?? Source2Content.FindMap(ExePath, map) ?? Source2Content.FindInMapDirs(ExePath, map) ?? map
            : IsSource2 ? HammerMcp.Core.Source2.VConsoleMaps.OpenMaps().FirstOrDefault() : null;

    /// <summary>A quoted or plain argument of the process command line that is an existing file named <paramref name="mapName"/>.</summary>
    private string? FromCommandLine(string mapName)
    {
        if (CommandLine is not { } cl)
            return null;
        var args = System.Text.RegularExpressions.Regex.Matches(cl, @"""([^""]+)""|(\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        return args.Skip(1).FirstOrDefault(a => Path.GetFileName(a).Equals(mapName, StringComparison.OrdinalIgnoreCase) && Path.IsPathRooted(a) && File.Exists(a));
    }

    public string MainTitle => WindowTitles.FirstOrDefault(t => t.Contains('[')) ?? WindowTitles.FirstOrDefault() ?? Name;

    /// <summary>The first process that owns a shell window (what the Python smoke scripts use).</summary>
    public static HammerProcess? FindShellOwner() =>
        ShellOwners().Select(o => FromPid(o.Pid, o.Shell)).FirstOrDefault(p => p is not null);

    /// <summary>Editors: shell-window owners + known editor exe names; with <paramref name="allProcesses"/> every process with a window.</summary>
    public static List<HammerProcess> List(bool allProcesses)
    {
        var shells = ShellOwners().GroupBy(o => o.Pid).ToDictionary(g => g.Key, g => g.First().Shell);
        var result = new Dictionary<int, HammerProcess>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var pid = process.Id;
                var interesting = shells.ContainsKey(pid)
                                  || IsEditorName(process.ProcessName)
                                  || (Source2Games.Contains(process.ProcessName) && HasSource2Hammer(pid))
                                  || (allProcesses && SafeMainWindow(process) != 0);
                if (!interesting)
                    continue;
                if (FromPid(pid, shells.GetValueOrDefault(pid)) is { } info)
                    result[pid] = info;
            }
        }
        return [.. result.Values.OrderByDescending(p => p.HasShellChannel).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Re-reads windows and titles of a process; null if it exited.</summary>
    public static HammerProcess? Refresh(int pid)
    {
        var shell = ShellOwners().FirstOrDefault(o => o.Pid == pid).Shell;
        return FromPid(pid, shell);
    }

    private static HammerProcess? FromPid(int pid, nint shellWindow)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var windows = VisibleWindows((uint)pid);
            var main = windows.FirstOrDefault(w => w.Title.Contains('[')).Hwnd;
            if (main == 0)
                main = windows.FirstOrDefault().Hwnd;
            return new HammerProcess(pid, process.ProcessName, QueryExePath((uint)pid) ?? "?", shellWindow, main,
                [.. windows.Select(w => w.Title)]);
        }
        catch (ArgumentException)
        {
            return null; // exited
        }
    }

    private static bool HasSource2Hammer(int pid) =>
        QueryExePath((uint)pid) is { } exe && Path.GetDirectoryName(exe) is { } dir && File.Exists(Path.Combine(dir, "tools", "hammer.dll"));

    private static nint SafeMainWindow(Process process)
    {
        try
        {
            return process.MainWindowHandle;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    private static IEnumerable<(int Pid, nint Shell)> ShellOwners()
    {
        nint hwnd = 0;
        while ((hwnd = NativeMethods.FindWindowEx(0, hwnd, ShellChannel.WindowName, ShellChannel.WindowName)) != 0)
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            yield return ((int)pid, hwnd);
        }
    }

    private static unsafe string? QueryExePath(uint pid)
    {
        var process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == 0)
            return null;
        try
        {
            var buffer = stackalloc char[1024];
            uint size = 1024;
            return NativeMethods.QueryFullProcessImageName(process, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            NativeMethods.CloseHandle(process);
        }
    }

    /// <summary>Command line of the process (e.g. to see -insecure / -tools of a Source 2 game); null if it cannot be read.</summary>
    public string? CommandLine => QueryCommandLine((uint)ProcessId);

    private static unsafe string? QueryCommandLine(uint pid)
    {
        var process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == 0)
            return null;
        try
        {
            NativeMethods.NtQueryInformationProcess(process, NativeMethods.ProcessCommandLineInformation, null, 0, out var needed);
            if (needed <= 0 || needed > 1 << 20)
                return null;
            var buffer = new byte[needed];
            fixed (byte* p = buffer)
            {
                if (NativeMethods.NtQueryInformationProcess(process, NativeMethods.ProcessCommandLineInformation, p, needed, out _) != 0)
                    return null;
                // UNICODE_STRING { ushort Length; ushort MaximumLength; (padding) char* Buffer } then the characters
                var length = *(ushort*)p;
                var text = *(char**)(p + IntPtr.Size);
                return text == null ? null : new string(text, 0, length / 2);
            }
        }
        finally
        {
            NativeMethods.CloseHandle(process);
        }
    }

    /// <summary>Visible titled top-level windows of a process (editor windows and message boxes).</summary>
    /// <param name="pid">Process id.</param>
    /// <param name="classPrefix">Window class prefix, e.g. "Qt": the game's own window does not answer UI Automation for 10 s.</param>
    public static IReadOnlyList<(nint Hwnd, string Title)> TopWindows(int pid, string classPrefix) =>
        [.. VisibleWindows((uint)pid).Where(w => ClassName(w.Hwnd).StartsWith(classPrefix, StringComparison.Ordinal))];

    private static unsafe string ClassName(nint hwnd)
    {
        var buffer = stackalloc char[128];
        return new string(buffer, 0, NativeMethods.GetClassName(hwnd, buffer, 128));
    }

    private static unsafe List<(nint Hwnd, string Title)> VisibleWindows(uint pid)
    {
        var windows = new List<(nint, string)>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid || !NativeMethods.IsWindowVisible(hwnd))
                return true;
            var length = NativeMethods.GetWindowTextLength(hwnd);
            if (length <= 0)
                return true;
            var buffer = new char[length + 1];
            fixed (char* p = buffer)
            {
                var n = NativeMethods.GetWindowText(hwnd, p, buffer.Length);
                windows.Add((hwnd, new string(buffer, 0, n)));
            }
            return true;
        }, 0);
        return windows;
    }
}
