using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using HammerMcp.Core.Source2;
using HammerMcp.Shell;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>
/// Source 2 Hammer through the game's own developer console (VConsole2, TCP 127.0.0.1:29000) - the official channel
/// vconsole2.exe uses; nothing is injected. Only an allowlist of harmless commands is accepted.
/// </summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class Source2Tools(HammerTarget target, ActivityLog log)
{
    /// <summary>Commands (first word) the agent may run: Hammer info, forcing an autosave, help / search.</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "hammer_map_files", "hammer_prefab_tree", "hammer_force_autosave", "hammer_commands",
        "find", "help", "status", "version", "echo",
    };

    [McpServerTool(Name = "source2_console")]
    [Description("Source 2 Hammer (CS2, Dota 2, HL:A) only: runs one allowlisted command in the game's developer console (VConsole2, TCP 127.0.0.1:29000) and returns the printed text. Allowed: hammer_map_files (maps open in Hammer), hammer_force_autosave (writes an autosave with unsaved edits), hammer_prefab_tree, hammer_commands, find <text>, help <command>, status, version, echo. If the connection is refused, ask the user to close vconsole2.exe (it may hold the single connection) or start the game with -vconsole.")]
    public async Task<object> Source2Console(
        [Description("Console command, e.g. hammer_map_files")] string command,
        [Description("Seconds to collect the output")] double waitSeconds = 2,
        [Description("Debug: also return the first bytes of each message (hex)")] bool raw = false,
        CancellationToken cancellationToken = default)
    {
        var process = target.Current();
        if (process is null)
            return new { error = "no Hammer is attached" };
        if (!process.IsSource2)
            return new { error = "source2_console works only with Source 2 Hammer (CS2, Dota 2, HL:A)" };
        var word = command.Trim().Split(' ', 2)[0];
        if (!Allowed.Contains(word) || command.Contains(';') || command.Contains('\n'))
            return new { error = $"'{word}' is not allowed (one command, no ';')", allowed = Allowed.Order() };
        try
        {
            using var client = await VConsoleClient.ConnectAsync(ct: cancellationToken);
            var messages = await client.RunRawAsync(command.Trim(), TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0.5, 15)), cancellationToken);
            var output = string.Join("\n", messages.Where(m => m.Type == "PRNT").Select(m => m.Text).Where(t => t.Length > 0));
            log.Write($"vconsole: {command.Trim()} -> {output.Length} chars");
            return new
            {
                command = command.Trim(),
                output,
                game = client.AppInfo,
                rawMessages = raw ? messages.Take(12).Select(m => $"{m.Type} {m.Payload.Length}: {Convert.ToHexString(m.Payload.AsSpan(0, Math.Min(48, m.Payload.Length)))}") : null,
            };
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or IOException)
        {
            return new
            {
                error = $"VConsole at 127.0.0.1:{VConsoleClient.DefaultPort} not reachable: {e.Message}",
                hint = "close vconsole2.exe if it is open (one client at a time) or add -vconsole to the game's launch options",
            };
        }
    }

    [McpServerTool(Name = "source2_open_map", Destructive = false)]
    [Description("Source 2 Hammer (CS2, Dota 2) only: opens a saved .vmap in Hammer (starts Hammer if only the Asset Browser is open). The map must belong to the addon the tools were started with. A map that is already open is only brought up: Hammer does NOT re-read a file that changed on disk.")]
    public async Task<object> Source2OpenMap([Description("Full path of the .vmap")] string map, CancellationToken cancellationToken = default)
    {
        if (Refusal(out var process) is { } refusal)
            return new { ok = false, error = refusal };
        if (!Path.IsPathFullyQualified(map) || !File.Exists(map) || ToolMessages.AssetName(map) is not { } asset)
            return new { ok = false, error = "give the full path of an existing .vmap under the addon's content\\...\\maps folder" };
        if (asset.IndexOfAny(['"', ';']) >= 0)
            return new { ok = false, error = "a map name with a quote or ';' cannot be sent through the console" };
        var full = Path.GetFullPath(map);
        var wasOpen = false;
        var isOpen = false;
        var (channel, problem) = await Post($"open_asset \"{asset}\"", ToolMessages.OpenAsset(asset), async (console, send) =>
        {
            async Task<bool> Listed() => VConsoleClient.MapFiles(await console.RunAsync("hammer_map_files", TimeSpan.FromSeconds(1), cancellationToken))
                .Contains(full, StringComparer.OrdinalIgnoreCase);
            wasOpen = await Listed();
            await send();
            // a map with prefabs loads for tens of seconds; an error window stops the console from answering
            for (var end = DateTime.UtcNow + TimeSpan.FromSeconds(30); !isOpen && DateTime.UtcNow < end;)
                isOpen = await Listed();
        }, cancellationToken);
        log.Write($"source2 open: {asset} via {channel} -> {problem ?? (isOpen ? "open" : "sent")}");
        var messages = Source2Ui.Read(process!.ProcessId, undoHistory: false).Messages;
        return new
        {
            ok = problem is null && isOpen && messages.Count == 0,
            asset,
            error = problem,
            channel,
            wasOpen,
            isOpen,
            messages,
            note = isOpen ? null : "not confirmed: check hammer_map_files (source2_console) a little later",
        };
    }

    [McpServerTool(Name = "source2_select", Destructive = false, Idempotent = true)]
    [Description("Source 2 Hammer (CS2, Dota 2) only: selects an object of the open map by its id (as in find_entities) and shows it to the user. Returns what Hammer then shows as selected. Changes only the selection.")]
    public async Task<object> Source2Select([Description("Object id from the .vmap")] int id, CancellationToken cancellationToken = default)
    {
        if (Refusal(out var process) is { } refusal)
            return new { ok = false, error = refusal };
        if (process!.OpenMapPath is not { } map || ToolMessages.AssetName(map) is not { } asset || !File.Exists(map))
            return new { ok = false, error = "no saved .vmap is open in Hammer" };
        var expected = VmapMap.ReadCached(map, expandPrefabs: false).Entities.FirstOrDefault(e => e.Id == id);
        if (asset.IndexOfAny(['"', ';']) >= 0)
            return new { ok = false, error = "a map name with a quote or ';' cannot be sent through the console" };
        var (channel, problem) = await Post($"tool_request hammer {{ reveal_hammer_id = \"{id}\" map_name = \"{asset}\" }}",
            ToolMessages.RevealHammerId(id, asset), (_, send) => send(), cancellationToken);
        log.Write($"source2 select: {id} in {asset} via {channel} -> {problem ?? "sent"}");
        if (problem is not null)
            return new { ok = false, error = problem };
        await Task.Delay(300, cancellationToken); // the property panel follows the selection
        var ui = Source2Ui.Read(process.ProcessId, undoHistory: false);
        var matches = expected is not null && ui.Selected is { } s && s.ClassName.Equals(expected.ClassName, StringComparison.OrdinalIgnoreCase);
        return new
        {
            ok = matches,
            channel,
            selected = ui.Selected,
            expected = expected is null ? null : new { expected.ClassName, expected.TargetName },
            messages = ui.Messages,
            note = matches ? null : expected is null
                ? "the saved map has no entity with this id (Hammer ignores an unknown id silently); a mesh id cannot be confirmed"
                : "Hammer does not show the expected object: the map in memory may differ from the file",
        };
    }

    [McpServerTool(Name = "source2_ui", ReadOnly = true)]
    [Description("Source 2 Hammer (CS2, Dota 2) only: reads Hammer's windows through Windows UI Automation: class and name of the selected entity, the undo history, and message windows that block the tools.")]
    public object Source2UiState() =>
        target.Current() is { IsSource2: true } process ? Source2Ui.Read(process.ProcessId) : new { error = NotSource2 };

    [McpServerTool(Name = "source2_close_message", Destructive = true)]
    [Description("Source 2 Hammer (CS2, Dota 2) only: closes a message window that has a single button (e.g. 'Error opening file' - OK). A window with a choice is left to the user. Ask the user first: CS2 (2026-12) crashes when 'Error opening file' is closed, by anyone, after a failed request to open a map. An autosave is requested first; with unsaved edits and no confirmed autosave the window is left open. The answer says whether the game is still running.")]
    public async Task<object> Source2CloseMessage(CancellationToken cancellationToken = default)
    {
        if (target.Control.Paused)
            return new { ok = false, error = AgentControl.PausedReason };
        if (target.Current() is not { IsSource2: true } process)
            return new { ok = false, error = NotSource2 };
        if (!Source2Ui.Read(process.ProcessId, undoHistory: false).Messages.Any(m => m.Closable))
            return new { ok = false, error = "no message window with a single button is open" };
        var started = DateTime.Now;
        string? autosave = null;
        if (process.OpenMapPath is { } map && File.Exists(map) && VConsoleMaps.ForceAutosave() &&
            Source2Content.NewestAutosave(map) is { } file && File.GetLastWriteTime(file) >= started)
            autosave = file;
        // Hammer marks a changed map with " *" in the title; without an autosave a crash would lose those edits
        if (autosave is null && process.WindowTitles.Any(t => t.Contains(".vmap *", StringComparison.OrdinalIgnoreCase)))
            return new { ok = false, error = "the map has unsaved edits and no autosave could be confirmed: closing the window can crash the game, leave it to the user" };
        var closed = Source2Ui.CloseMessage(process.ProcessId);
        await Task.Delay(3000, cancellationToken); // the window goes away with the next frames; the CS2 crash takes 1-2 s
        var running = target.Current() is not null;
        log.Write($"source2 message closed: {closed?.Title ?? "none"}, game running: {running}");
        return new
        {
            ok = closed is not null && running,
            closed,
            autosave,
            gameRunning = running,
            left = running ? Source2Ui.Read(process.ProcessId, undoHistory: false).Messages : null,
            note = running ? null : "the game exited after the window was closed: tell the user",
        };
    }

    /// <summary>
    /// Sends through the developer console; if it is not reachable (vconsole2.exe holds the only connection), through the
    /// shared memory channel. The console comes first because the game silently drops some shared memory messages
    /// (Dota 2, 2026-12: 3 of 7), so a caller must check the outcome.
    /// </summary>
    private static async Task<(string Channel, string? Problem)> Post(string command, string document,
        Func<VConsoleClient, Func<Task>, Task> run, CancellationToken ct)
    {
        try
        {
            using var console = await VConsoleClient.ConnectAsync(ct: ct);
            await run(console, () => console.RunAsync(command, TimeSpan.FromMilliseconds(500), ct));
            return ("console", null);
        }
        catch (Exception e) when (e is SocketException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return ("shared memory", ToolMessages.Send(document, TimeSpan.FromSeconds(5)));
        }
    }

    private const string NotSource2 = "attach a Source 2 game with Workshop Tools first (CS2, Dota 2)";

    private string? Refusal(out HammerProcess? process)
    {
        process = target.Current();
        if (target.Control.Paused)
            return AgentControl.PausedReason;
        if (process is not { IsSource2: true })
            return NotSource2;
        // the channel is one per Windows session: with two games it is not known which one answers
        return HammerProcess.List(allProcesses: false).Count(p => p.IsSource2) > 1
            ? "more than one Source 2 game is running: close the other one" : null;
    }
}
