using System.Collections.Concurrent;
using System.Runtime.Versioning;
using HammerMcp.Shell;
using HammerShell.Client;

namespace HammerMcp.Server;

/// <summary>
/// The Hammer process the server works with: attached by the user in the app. Nothing attached = no target
/// (the tools then tell the agent to ask the user to attach a Hammer process).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HammerTarget
{
    private int? _attachedPid;
    private readonly ConcurrentDictionary<nint, (int Pid, string? Path, int Version)> _brushVersions = new();

    public int? AttachedPid => _attachedPid;

    /// <summary>Pause, user requests and recent activity (driven from Hammer's MCP menu through the adapter).</summary>
    public AgentControl Control { get; } = new();

    /// <summary>Approval mode: the agent's edits wait for the user's decision (off = edits run right away).</summary>
    public PendingChanges Changes { get; } = new();

    public HammerTarget()
    {
        // the stop button rejects everything still waiting for approval or queued to be applied
        const string paused = "rejected: the user paused the agent";
        Changes.Blocked = () => Control.Paused ? paused : null;
        Control.Changed += () =>
        {
            if (Control.Paused)
                Changes.Stop(paused);
        };
    }

    /// <summary>Connection to the injected adapter; null where the host has none (the CLI).</summary>
    public Adapter.AdapterLink? Adapter { get; set; }

    /// <summary>What the agent should ask the user for when nothing is attached (the app and the CLI differ).</summary>
    public string AttachHint { get; init; } = "ask the user to pick the Hammer process in Hammer-MCP and press Attach";

    public void Attach(int pid)
    {
        _brushVersions.Clear();
        _attachedPid = pid;
    }

    public void Detach()
    {
        _attachedPid = null;
        _brushVersions.Clear();
    }

    // Hammer increments the in-memory mapversion for Export without updating the open VMF.
    // Keep the exact version for that document so subsequent shell operations still work.
    internal void NoteBrushSnapshotVersion(HammerBrushWindow editor, string? path, int version)
    {
        if (_attachedPid == editor.ProcessId)
            _brushVersions[editor.Document] = (editor.ProcessId, path, version);
    }

    internal int? BrushSnapshotVersion(HammerProcess process, string path) =>
        !_brushVersions.IsEmpty &&
        _brushVersions.TryGetValue(HammerBrushWindow.ActiveDocument(process.MainWindow), out var snapshot) &&
        snapshot.Pid == process.ProcessId && string.Equals(snapshot.Path, path, StringComparison.OrdinalIgnoreCase)
            ? snapshot.Version : null;

    /// <summary>Fresh info about the target (windows, open map); null if it is not running.</summary>
    public HammerProcess? Current() =>
        _attachedPid is { } pid ? HammerProcess.Refresh(pid) : null;

    /// <summary>
    /// The file to read the open map from: the saved .vmf, or - with <paramref name="fromAutosave"/> - Hammer++'s newest
    /// autosave of it if that is newer (fresher than the last Ctrl+S). Null path = no saved map open.
    /// </summary>
    public (string? Path, string Source) MapSource(bool fromAutosave)
    {
        var process = Current();
        var map = process?.OpenMapPath;
        if (process is null || map is null || !File.Exists(map))
            return (null, "none");
        if (fromAutosave && process.IsSource2)
        {
            // Source 2: ask Hammer to autosave now (developer console), then read that autosave = the unsaved state
            var forced = HammerMcp.Core.Source2.VConsoleMaps.ForceAutosave();
            if (HammerMcp.Core.Maps.Source2Content.NewestAutosave(map) is { } s2)
                return (s2, $"autosave {System.IO.Path.GetFileName(s2)} ({System.IO.File.GetLastWriteTime(s2):HH:mm:ss}{(forced ? ", forced now" : "")})");
            return (map, forced ? "saved map (autosave forced, but no newer autosave found)" : "saved map (developer console not reachable: no autosave forced)");
        }
        if (fromAutosave)
        {
            var (dir, enabled) = HammerMcp.Core.Maps.Autosaves.HammerPlusPlusFolder(process.ExePath);
            if (dir is null)
                (dir, enabled) = HammerMcp.Core.Maps.Autosaves.StrataFolder(process.ExePath) is { Dir: not null } strata ? strata : StockAutosaveFolder();
            if (dir is not null && !enabled)
                return (map, $"saved map (autosaves are disabled in this Hammer's settings; folder '{dir}'{(HammerMcp.Core.Maps.Autosaves.IsAbsoluteWindowsPath(dir) ? "" : " is not an absolute path - set one in Hammer's options")})");
            if (dir is not null && enabled && HammerMcp.Core.Maps.Autosaves.NewerThanMap(dir, map) is { } autosave)
                return (autosave.Path, $"autosave {System.IO.Path.GetFileName(autosave.Path)} ({autosave.Written:HH:mm:ss}, newer than the saved map)");
            return (map, dir is null ? "saved map (autosave folder unknown: Hammer++ settings / registry 'Autosave Dir' empty)" : "saved map (no newer autosave)");
        }
        return (map, "saved map");
    }

    /// <summary>Stock Hammer: HKCU\Software\Valve\Hammer\General "Autosave Dir" / "Autosaves Enabled".</summary>
    private static (string? Dir, bool Enabled) StockAutosaveFolder()
    {
        const string key = @"HKEY_CURRENT_USER\Software\Valve\Hammer\General";
        var dir = Microsoft.Win32.Registry.GetValue(key, "Autosave Dir", null) as string;
        var enabled = Microsoft.Win32.Registry.GetValue(key, "Autosaves Enabled", 1) is not 0;
        return (string.IsNullOrWhiteSpace(dir) ? null : dir, enabled);
    }

    /// <summary>Shell channel bound to the target's shell window, resolved on every command.</summary>
    public ShellChannel Channel => new(() => Current()?.ShellWindow ?? 0);
}
