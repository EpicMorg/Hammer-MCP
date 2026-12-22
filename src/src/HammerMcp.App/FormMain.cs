using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using HammerMcp.Core.Maps;
using HammerMcp.Core.Pe;
using HammerMcp.Core.Registry;
using HammerMcp.Server;
using HammerMcp.Server.Adapter;
using HammerMcp.Server.Tools;
using HammerMcp.Shell;
using Microsoft.AspNetCore.Builder;

namespace HammerMcp.App;

public partial class FormMain : Form
{
    private const int MaxLogChars = 200_000;

    private static readonly Dictionary<McpMode, string> ModeHelp = new()
    {
        [McpMode.Auto] = "Best available for the attached Hammer: the adapter when you connected it (Connect adapter - Auto "
                         + "never injects by itself; it reads the live selection and camera where the build's memory layout is known), live edits through the shell channel and menu commands "
                         + "where a shell channel exists, otherwise read-only. Source 2 (CS2, Dota 2, HL:A): opens maps, selects entities and reads the map "
                         + "(.vmap and game files), never edits it and never injects - start the game with -tools -vconsole.",
        [McpMode.Basic] = "Read-only: the agent sees Hammer status and map files, but cannot change anything in Hammer "
                          + "(not even with a connected adapter: its MCP menu - pause, chat, log - still works). "
                          + "Works the same for Source 1, Source 2 (.vmap) and GoldSrc maps.",
        [McpMode.Shell] = "Live edits through Hammer's shell channel (create / keyvalue / rotate / delete entities) "
                          + "and menu commands (save, undo, redo, run map, check for problems). The map must be saved. "
                          + "Shell channel only: no adapter.",
        [McpMode.Advanced] = "Strict adapter mode, for debugging: everything that changes Hammer goes through the injected "
                             + "adapter only, an error without it. The adapter reads the live selection and camera but cannot edit yet, so edits, menu commands and "
                             + "compiles are refused - use Auto for work. The adapter goes only into a standalone Hammer exe "
                             + "of a known build, never into a game process (VAC / anti-cheat), so never for Source 2, and "
                             + "only when you press Connect adapter; it adds an MCP menu to Hammer (pause the agent, chat, activity log).",
    };

    private readonly HammerTarget _target = new();
    private readonly ActivityLog _log = new();
    private readonly AdapterLink _adapter;
    private readonly LogFile _logFile = new();
    private readonly ToolTip _toolTip = new();
    private HammerBuild? _attachedBuild;
    private bool _adapterBusy;
    private readonly HammerRegistry _registry = LoadRegistry();
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 2000 };
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _trayStartStop;
    private readonly Icon _iconStarted = LoadIcon("hammer-mcp-started.ico");
    private readonly Icon _iconStopped = LoadIcon("hammer-mcp-stopped.ico");

    private readonly VmfSummaryCache _mapCache = new();
    private (int Pid, Image? Icon)? _processIcon;

    private AppSettings _settings = AppSettings.Load();
    private WebApplication? _server;
    private bool _exiting;

    public FormMain()
    {
        InitializeComponent();
        Text = $"Hammer MCP Server {FormAbout.AppVersion}";

        _trayStartStop = new ToolStripMenuItem("Start server", null, async (_, _) => await ToggleServerAsync());
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Show", null, (_, _) => ShowFromTray());
        trayMenu.Items.Add(_trayStartStop);
        var copyConfig = new ToolStripMenuItem("Copy client config");
        foreach (var (client, text) in ClientConfigs.All)
            copyConfig.DropDownItems.Add(client, null, (_, _) => CopyText(text(_settings.ToServerOptions()), $"{client} config"));
        trayMenu.Items.Add(copyConfig);
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Exit", null, async (_, _) => await ExitAsync());
        _tray = new NotifyIcon { Icon = _iconStopped, Text = "Hammer-MCP (stopped)", ContextMenuStrip = trayMenu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowFromTray();

        _log.Line += AppendLog;
        _log.Line += _logFile.Write;
        _logFile.Failed += message => _log.Write(message);
        _logFile.Configure(_settings.SaveLogs ? _settings.EffectiveLogFolder : null);
        _log.Line += _target.Control.Remember;
        _adapter = new AdapterLink(_target, _log, _registry) { Mode = _settings.Mode };
        _target.Adapter = _adapter;
        _adapter.Changed += () => BeginInvoke(RefreshAttached);
        _target.Control.Changed += () => _ = _adapter.PushStateAsync();
        _target.Changes.Changed += () =>
        {
            _ = _adapter.PushStateAsync();
            if (IsHandleCreated)
                BeginInvoke(UpdatePendingUi);
        };
        _target.Changes.Arrived += change =>
        {
            _log.Write($"waiting for your approval: {change.Id} {change.Text}");
            _ = _adapter.NotifyAsync($"the agent wants to: {change.Text} - MCP > Pending changes, or the Hammer-MCP window");
            if (IsHandleCreated)
                BeginInvoke(() =>
                {
                    ShowPending();
                    _tray.ShowBalloonTip(3000, "Hammer-MCP: approve a change", change.Text, ToolTipIcon.Info);
                });
        };
        _target.Changes.Decided += change =>
            _log.Write($"{change.State.ToString().ToLowerInvariant()}: {change.Id} {change.Text}{(string.IsNullOrEmpty(change.Result) ? "" : $" -> {change.Result}")}");
        WireEvents();
        InitOpenCodeTab();
        AddGridCopyMenu(dataGridViewMetaInfoFromHammer);
        FillAddresses();
        comboBoxMCPMode.DataSource = Enum.GetValues<McpMode>();
        ShowSettings(_settings);
        checkBoxAskEdits.Checked = _settings.AskBeforeEdits;
        UpdateApplyButton();
        RefreshProcessList();
        UpdateAttachUi();
        _log.Write($"registry: {_registry.Builds.Count} known Hammer builds");
        if (_settings.LostSecrets.Count > 0)
            _log.Write($"settings: {string.Join(" and ", _settings.LostSecrets)} could not be decrypted (settings.json from another Windows user or machine) - set a new one"
                       + (_settings.LostSecrets.Contains("the server token") ? " (Settings tab: Generate, then copy the client config again); beyond localhost the server will not start without a token" : ""));
    }

    /// <summary>Right-click menu on a read-only grid: Copy (cell), Copy row ("key: value"), Copy all. Right-click selects the cell first.</summary>
    private static void AddGridCopyMenu(DataGridView grid)
    {
        static string Cell(DataGridViewCell? c) => c?.Value?.ToString() ?? "";
        static string Row(DataGridViewRow r) => string.Join(": ", r.Cells.Cast<DataGridViewCell>().Select(Cell));
        static void Put(string text)
        {
            if (text.Length > 0)
                Clipboard.SetText(text);
        }

        var menu = new ContextMenuStrip();
        var copy = new ToolStripMenuItem("Copy", null, (_, _) => Put(Cell(grid.CurrentCell))) { ShortcutKeyDisplayString = "Ctrl+C" };
        var copyRow = new ToolStripMenuItem("Copy row", null, (_, _) =>
        {
            if (grid.CurrentCell is { RowIndex: >= 0 } c)
                Put(Row(grid.Rows[c.RowIndex]));
        });
        var copyAll = new ToolStripMenuItem("Copy all", null, (_, _) =>
            Put(string.Join(Environment.NewLine, grid.Rows.Cast<DataGridViewRow>().Where(r => !r.IsNewRow).Select(Row))));
        menu.Items.AddRange([copy, copyRow, new ToolStripSeparator(), copyAll]);
        menu.Opening += (_, e) =>
        {
            var any = grid.Rows.Count > 0;
            copy.Enabled = copyRow.Enabled = any && grid.CurrentCell is not null;
            copyAll.Enabled = any;
        };
        grid.ContextMenuStrip = menu;
        // select the cell under the mouse before the menu opens
        grid.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && e.ColumnIndex >= 0)
                grid.CurrentCell = grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
        };
    }

    private void WireEvents()
    {
        buttonServerStartStop.Click += async (_, _) => await ToggleServerAsync();
        buttonAttachOrDetach.Click += (_, _) => ToggleAttach();
        buttonAdapter.Click += async (_, _) => await ToggleAdapterAsync();
        checkBoxAskEdits.CheckedChanged += (_, _) =>
        {
            _target.Changes.AskUser = checkBoxAskEdits.Checked;
            if (_settings.AskBeforeEdits != checkBoxAskEdits.Checked)
            {
                _settings = _settings with { AskBeforeEdits = checkBoxAskEdits.Checked };
                _settings.Save(); // a runtime switch, not a Settings-tab field: saved right away, no Apply
            }
            _log.Write(checkBoxAskEdits.Checked
                ? "approval mode on: the agent's edits wait for you (Pending changes)"
                : "approval mode off: the agent's edits run right away");
        };
        buttonPending.Click += (_, _) => ShowPending();
        checkBoxShowProcess.CheckedChanged += (_, _) => RefreshProcessList();
        comboBoxProcessList.DropDown += (_, _) => RefreshProcessList();
        comboBoxMCPMode.SelectedIndexChanged += (_, _) =>
            textBoxMCPModeHelpText.Text = comboBoxMCPMode.SelectedItem is McpMode m ? ModeHelp[m] : "";
        buttonGenerateSecurityToken.Click += (_, _) => textBoxSecurityToken.Text = NewToken();
        buttonCopySecurityToken.Click += (_, _) => CopyText(textBoxSecurityToken.Text, "token");
        buttonApply.Click += async (_, _) => await ApplySettingsAsync();
        button1.Click += (_, _) => ShowSettings(new AppSettings());
        comboBoxMCPMode.SelectedIndexChanged += (_, _) => UpdateApplyButton();
        comboBoxAdaptersAndAdresses.SelectedIndexChanged += (_, _) => UpdateApplyButton();
        textBoxPort.TextChanged += (_, _) => UpdateApplyButton();
        textBoxSecurityToken.TextChanged += (_, _) => UpdateApplyButton();
        checkBoxSaveLogs.CheckedChanged += (_, _) => UpdateApplyButton();
        textBoxLogFolder.TextChanged += (_, _) => UpdateApplyButton();
        buttonBrowseLogFolder.Click += (_, _) => BrowseLogFolder();
        buttonOpenLogFolder.Click += (_, _) => OpenLogFolder();
        exitToolStripMenuItem.Click += async (_, _) => await ExitAsync();
        aboutToolStripMenuItem.Click += (_, _) =>
        {
            using var about = new FormAbout();
            about.ShowDialog(this);
        };
        _refreshTimer.Tick += (_, _) => RefreshAttached();
        FormClosing += OnFormClosing;
    }

    // ---- process / attach ------------------------------------------------------------------------------------

    private sealed record ProcessItem(HammerProcess Process)
    {
        public override string ToString() =>
            $"{Process.Name} ({Process.ProcessId}){(Process.HasShellChannel ? " [shell]" : "")} - {Process.MainTitle}";
    }

    private void RefreshProcessList()
    {
        var selectedPid = (comboBoxProcessList.SelectedItem as ProcessItem)?.Process.ProcessId ?? _target.AttachedPid;
        var items = HammerProcess.List(checkBoxShowProcess.Checked).Select(p => new ProcessItem(p)).ToArray();
        comboBoxProcessList.BeginUpdate();
        comboBoxProcessList.Items.Clear();
        comboBoxProcessList.Items.AddRange(items);
        comboBoxProcessList.SelectedItem = items.FirstOrDefault(i => i.Process.ProcessId == selectedPid) ?? items.FirstOrDefault();
        comboBoxProcessList.EndUpdate();
    }

    private void ToggleAttach()
    {
        if (_target.AttachedPid is not null)
        {
            _log.Write($"detached from pid {_target.AttachedPid}");
            _ = _adapter.DisconnectAsync(); // the adapter unloads itself: no MCP menu left in a Hammer nobody serves
            _target.Detach();
        }
        else if (comboBoxProcessList.SelectedItem is ProcessItem item)
        {
            _target.Attach(item.Process.ProcessId);
            _log.Write($"attached to {item.Process.Name} ({item.Process.ProcessId}) {item.Process.ExePath}"
                       + (item.Process.HasShellChannel ? ""
                           : item.Process.IsSource2 ? " - Source 2 Hammer: maps are read, opened and entities selected, never edited"
                           : " - no shell channel: read-only + menu commands"));
            if (_settings.Mode is McpMode.Auto or McpMode.Advanced)
                _ = ConnectLoadedAdapterAsync();
        }
        UpdateAttachUi();
    }

    /// <summary>An adapter already loaded in this Hammer (e.g. the app was restarted): just connect to it, never inject.</summary>
    private async Task ConnectLoadedAdapterAsync()
    {
        try
        {
            if (await _adapter.ConnectExistingAsync() is { } connected)
                _log.Write($"adapter: already loaded in this Hammer - {connected}");
        }
        catch (Exception e)
        {
            _log.Write($"adapter: could not connect to the loaded adapter: {e.Message}");
        }
    }

    private void UpdateAttachUi()
    {
        var attached = _target.AttachedPid is not null;
        buttonAttachOrDetach.Text = attached ? "Detach" : "Attach";
        comboBoxProcessList.Enabled = !attached;
        checkBoxShowProcess.Enabled = !attached;
        groupBoxMetaInfoFromHammer.Enabled = attached;
        _refreshTimer.Enabled = attached;
        UpdateStartButton();
        RefreshAttached();
    }

    private void RefreshAttached()
    {
        if (_target.AttachedPid is not { } pid)
        {
            labelProcessName.Text = "<not attached>";
            _attachedBuild = null;
            UpdateAdapterButton(null);
            UpdateProcessImage(null);
            dataGridViewMetaInfoFromHammer.Rows.Clear();
            SetStatus("Process not selected", Properties.Resources.warning_circle_16);
            return;
        }

        var process = HammerProcess.Refresh(pid);
        if (process is null)
        {
            _log.Write($"process {pid} exited - detached");
            _target.Detach();
            UpdateAttachUi();
            SetStatus($"Process {pid} exited", Properties.Resources.deny_circle_16);
            return;
        }

        var (build, dll) = StatusTools.Identify(_registry, process.ExePath);
        _attachedBuild = build;
        labelProcessName.Text = process.MainTitle;
        UpdateProcessImage(process);
        var who = $"{process.Name} ({process.ProcessId})";
        if (_adapter.Hello is { } a)
        {
            // the adapter is connected: say what it gives instead of the "read-only" warning of the channel check
            var parts = new List<string> { $"adapter {a.Adapter} connected" };
            if (_adapter.CanReadLive)
                parts.Add(_adapter.CanReadCamera ? "live selection and camera" : "live selection");
            parts.Add(process.HasShellChannel ? "shell channel OK" : "no shell channel: no live edits");
            if (_target.Control.Paused)
                parts.Add("agent PAUSED");
            SetStatus($"Attached to {who}: {string.Join(", ", parts)}",
                _target.Control.Paused ? Properties.Resources.warning_circle_16 : Properties.Resources.check_circle_16);
        }
        else if (process.HasShellChannel)
            SetStatus($"Attached to {who}, shell channel OK", Properties.Resources.check_circle_16);
        else if (process.IsSource2)
            SetStatus($"Attached to {who}: Source 2 Hammer - open maps, select entities, read the map; no edits",
                Properties.Resources.warning_circle_16);
        else if (dll is not null || process.IsKnownEditorName)
        {
            string adapterHint = "";
            if (build is { Memory.Count: > 0, InjectAdapter: not null })
                adapterHint = build.Memory.ContainsKey("doc.views") ? "; adapter: live selection, camera" : "; adapter: live selection";
            SetStatus($"Attached to {who}: no shell channel - read-only + menu{adapterHint}", Properties.Resources.warning_circle_16);
        }
        else
            SetStatus($"Attached to {who}: not a Hammer editor", Properties.Resources.deny_circle_16);
        ShowMetaInfo(process, build, dll);
        UpdateAdapterButton(process);
    }

    // ---- approval mode -----------------------------------------------------------------------------------------

    private FormPending? _pendingForm;

    private void ShowPending()
    {
        _pendingForm ??= new FormPending(_target.Changes, _iconStarted);
        _pendingForm.Popup();
    }

    private void UpdatePendingUi()
    {
        var n = _target.Changes.Count;
        buttonPending.Text = $"Pending changes ({n})...";
        buttonPending.Font = new Font(buttonPending.Font, n > 0 ? FontStyle.Bold : FontStyle.Regular);
    }

    // ---- adapter (Advanced) ----------------------------------------------------------------------------------

    /// <summary>Why the attached Hammer cannot get the adapter, or null. Never offered for Source 2 / unknown builds / games.</summary>
    private string? AdapterBlocked(HammerProcess? process) =>
        process is null ? "no Hammer attached"
        : _settings.Mode is McpMode.Basic or McpMode.Shell ? $"MCP Mode {_settings.Mode} does not use the adapter (Auto or Advanced do; Settings > MCP Mode)"
        : AdapterInjector.CannotInject(process.ExePath, _attachedBuild);

    private void UpdateAdapterButton(HammerProcess? process)
    {
        var connected = _adapter.Connected;
        var blocked = connected ? null : AdapterBlocked(process);
        buttonAdapter.Text = connected ? "Disconnect adapter" : "Connect adapter";
        buttonAdapter.Enabled = !_adapterBusy && (connected || blocked is null);
        _toolTip.SetToolTip(buttonAdapter, connected
            ? "Unload the adapter from Hammer (its MCP menu disappears; Hammer keeps running)"
            : blocked ?? "Inject the Hammer-MCP adapter into this Hammer: adds an MCP menu (pause the agent, chat with the agent, activity log, pending changes)");
    }

    private async Task ToggleAdapterAsync()
    {
        _adapterBusy = true;
        buttonAdapter.Enabled = false;
        try
        {
            if (_adapter.Connected)
            {
                await _adapter.DisconnectAsync();
                return;
            }
            var result = await _adapter.ConnectAsync(_attachedBuild);
            if (!_adapter.Connected)
                MessageBox.Show(this, result, "Hammer-MCP: adapter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            _log.Write($"adapter: {e.Message}");
            MessageBox.Show(this, e.Message, "Hammer-MCP: adapter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _adapterBusy = false;
            RefreshAttached();
        }
    }

    /// <summary>Icon of the attached exe; otherwise green while the server runs, red when it is stopped.</summary>
    private void UpdateProcessImage(HammerProcess? process)
    {
        if (process is not null && _processIcon?.Pid != process.ProcessId)
            _processIcon = (process.ProcessId, ExtractExeIcon(process.ExePath));
        var image = process is not null ? _processIcon?.Icon : null;
        image ??= _server is not null ? Properties.Resources.hammer_mcp_green_48 : Properties.Resources.hammer_mcp_red_48;
        if (!ReferenceEquals(pictureBoxProcessImage.Image, image))
            pictureBoxProcessImage.Image = image;
    }

    private static Image? ExtractExeIcon(string exePath)
    {
        try
        {
            using var icon = Icon.ExtractIcon(exePath, 0, 48);
            return icon?.ToBitmap();
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void ShowMetaInfo(HammerProcess process, HammerBuild? build, string? dll)
    {
        var pe = PeHeader.TryRead(process.ExePath);
        var rows = new List<(string Key, string? Value)>
        {
            ("Process", $"{process.Name} ({process.ProcessId})"),
            ("Executable", process.ExePath),
            ("Command line", process.CommandLine),
            ("Architecture", pe?.Arch),
            ("Linked", pe?.Linked.ToString("yyyy-MM-dd")),
            ("Editor DLL", dll),
            ("Known build", build is null ? (dll is null ? null : "unknown (not in registry)") : $"{build.Id} ({build.Family})"),
            ("Shell channel", process.HasShellChannel ? $"yes (0x{process.ShellWindow:X})" : "no"),
            ("Main window", process.MainWindow == 0 ? null : $"0x{process.MainWindow:X}"),
            ("Open map", process.OpenMapPath),
            ("Adapter", _adapter.Hello is { } a ? $"{a.Adapter} {a.Version}, build {a.Build}"
                : AdapterBlocked(process) is { } why ? $"not available: {why}" : "available (Connect adapter)"),
        };
        AddMapRows(rows, process.OpenMapPath);

        var grid = dataGridViewMetaInfoFromHammer;
        if (grid.Rows.Count != rows.Count)
        {
            grid.Rows.Clear();
            foreach (var (key, value) in rows)
                grid.Rows.Add(key, value ?? "-");
            return;
        }
        for (var i = 0; i < rows.Count; i++)
        {
            grid.Rows[i].Cells[0].Value = rows[i].Key;
            grid.Rows[i].Cells[1].Value = rows[i].Value ?? "-";
        }
    }

    /// <summary>Map rows from the saved .vmf (re-read only when the file changes).</summary>
    private void AddMapRows(List<(string Key, string? Value)> rows, string? mapPath)
    {
        if (mapPath is null || !mapPath.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase) || !File.Exists(mapPath))
            return;
        VmfSummary? map;
        try
        {
            map = _mapCache.Get(mapPath);
        }
        catch (IOException e)
        {
            rows.Add(("Map", $"cannot read: {e.Message}"));
            return;
        }
        if (map is null)
            return;
        var file = new FileInfo(mapPath);
        rows.Add(("Map: saved", $"{file.LastWriteTime:yyyy-MM-dd HH:mm:ss}, {file.Length / 1024.0 / 1024.0:0.0} MiB"));
        rows.Add(("Map: mapversion", map.MapVersion?.ToString()));
        rows.Add(("Map: editor", $"version {map.EditorVersion}, build {map.EditorBuild}, format {map.FormatVersion}{(map.Prefab ? ", prefab" : "")}"));
        rows.Add(("Map: entities", $"{map.Entities} (point {map.PointEntities}, brush {map.BrushEntities}), {map.EntityClasses} classes"));
        rows.Add(("Map: brushes", $"{map.Brushes} (world {map.WorldBrushes})"));
        rows.Add(("Map: top classes", string.Join(", ", map.Classes.Take(5).Select(c => $"{c.Key} {c.Value}"))));
        rows.Add(("Map: skybox", map.SkyName));
        rows.Add(("Map: visgroups / hidden", $"{map.Visgroups} / {map.HiddenObjects}"));
    }

    private void SetStatus(string text, Image icon)
    {
        toolStripStatusAttaching.Text = text;
        toolStripStatusAttaching.ToolTipText = text; // the label is clipped to the window width
        toolStripStatusAttaching.Image = icon;
    }

    // ---- server ----------------------------------------------------------------------------------------------

    /// <summary>Start needs an attached Hammer; Stop is always available.</summary>
    private void UpdateStartButton()
    {
        var canToggle = _server is not null || _target.AttachedPid is not null;
        buttonServerStartStop.Enabled = canToggle;
        _trayStartStop.Enabled = canToggle;
    }

    private bool _toggling;

    /// <summary>
    /// Start or stop. A second click while the first is still starting the host (a double click, or UI Automation
    /// delivering Invoke twice) is ignored - before, it saw the half-started server and stopped it a second later.
    /// </summary>
    private async Task ToggleServerAsync()
    {
        if (_toggling || (_server is null && _target.AttachedPid is null))
            return;
        _toggling = true;
        buttonServerStartStop.Enabled = false;
        _trayStartStop.Enabled = false;
        try
        {
            if (_server is null)
                await StartServerAsync();
            else
                await StopServerAsync();
        }
        finally
        {
            _toggling = false;
            UpdateStartButton();
        }
    }

    private async Task StartServerAsync()
    {
        var options = _settings.ToServerOptions();
        try
        {
            _server = HammerMcpHost.Build(options, _target, _log);
            await _server.StartAsync();
        }
        catch (Exception e)
        {
            _server = null;
            _log.Write($"server failed to start: {e.Message}");
            MessageBox.Show(this, e.Message, "Hammer-MCP: server failed to start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _log.Write($"server started: {options.Url} (mode {options.Mode}{(string.IsNullOrEmpty(options.Token) ? ", no token" : ", token required")})");
        UpdateServerUi(options);
    }

    private async Task StopServerAsync()
    {
        if (_server is null)
            return;
        await _server.StopAsync();
        await _server.DisposeAsync();
        _server = null;
        _log.Write("server stopped");
        UpdateServerUi(null);
    }

    private void UpdateServerUi(HammerMcpServerOptions? running)
    {
        var started = running is not null;
        buttonServerStartStop.Text = started ? "Stop" : "Start";
        _trayStartStop.Text = started ? "Stop server" : "Start server";
        _tray.Icon = started ? _iconStarted : _iconStopped;
        Icon = started ? _iconStarted : _iconStopped;
        var text = started ? $"Hammer-MCP {running!.Url}" : "Hammer-MCP (stopped)";
        _tray.Text = text.Length > 63 ? text[..63] : text; // NotifyIcon limit
        RefreshAttached(); // the process image falls back to green/red by server state
        UpdateStartButton();
    }

    // ---- settings --------------------------------------------------------------------------------------------

    private sealed record AddressItem(string Address, string Label)
    {
        public override string ToString() => Label;
    }

    private void FillAddresses()
    {
        var items = new List<AddressItem>
        {
            new("127.0.0.1", "localhost (127.0.0.1)"),
            new("0.0.0.0", "All interfaces (0.0.0.0)"),
        };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
        {
            foreach (var ip in nic.GetIPProperties().UnicastAddresses)
            {
                if (ip.Address.AddressFamily == AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(ip.Address))
                    items.Add(new AddressItem(ip.Address.ToString(), $"{ip.Address} ({nic.Name})"));
            }
        }
        comboBoxAdaptersAndAdresses.Items.Clear();
        comboBoxAdaptersAndAdresses.Items.AddRange([.. items]);
    }

    private void ShowSettings(AppSettings settings)
    {
        comboBoxMCPMode.SelectedItem = settings.Mode;
        var address = comboBoxAdaptersAndAdresses.Items.Cast<AddressItem>().FirstOrDefault(a => a.Address == settings.BindAddress);
        if (address is null)
        {
            address = new AddressItem(settings.BindAddress, $"{settings.BindAddress} (not available now)");
            comboBoxAdaptersAndAdresses.Items.Add(address);
        }
        comboBoxAdaptersAndAdresses.SelectedItem = address;
        textBoxPort.Text = settings.Port.ToString();
        textBoxSecurityToken.Text = settings.Token;
        checkBoxSaveLogs.Checked = settings.SaveLogs;
        textBoxLogFolder.PlaceholderText = AppSettings.DefaultLogFolder;
        textBoxLogFolder.Text = settings.LogFolder;
    }

    /// <summary>The log folder as typed on the Settings tab (empty = the default one).</summary>
    private string FormLogFolder() =>
        string.IsNullOrWhiteSpace(textBoxLogFolder.Text) ? AppSettings.DefaultLogFolder : textBoxLogFolder.Text.Trim();

    private void BrowseLogFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Folder for Hammer-MCP log files",
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(FormLogFolder()) ? FormLogFolder() : "",
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            textBoxLogFolder.Text = dialog.SelectedPath;
    }

    private void OpenLogFolder()
    {
        var folder = FormLogFolder();
        try
        {
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, $"Cannot open {folder}: {e.Message}", "Hammer-MCP", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Settings as currently shown on the Settings tab (token trimmed; port 0 if not a number).</summary>
    private AppSettings SettingsFromForm() => KeepOpenCode(new()
    {
        Mode = comboBoxMCPMode.SelectedItem is McpMode m ? m : McpMode.Auto,
        BindAddress = (comboBoxAdaptersAndAdresses.SelectedItem as AddressItem)?.Address ?? "127.0.0.1",
        Port = int.TryParse(textBoxPort.Text, out var port) ? port : 0,
        Token = textBoxSecurityToken.Text.Trim(),
        SaveLogs = checkBoxSaveLogs.Checked,
        LogFolder = textBoxLogFolder.Text.Trim(),
        AskBeforeEdits = _settings.AskBeforeEdits,
    });

    /// <summary>The OpenCode tab saves itself: the Settings tab keeps what is saved there.</summary>
    private AppSettings KeepOpenCode(AppSettings s) => s with
    {
        OpenCodeEnabled = _settings.OpenCodeEnabled,
        OpenCodeUrl = _settings.OpenCodeUrl,
        OpenCodeUsername = _settings.OpenCodeUsername,
        OpenCodePassword = _settings.OpenCodePassword,
        OpenCodeSession = _settings.OpenCodeSession,
    };

    /// <summary>Apply is enabled only when the form differs from the saved settings.</summary>
    private void UpdateApplyButton() => buttonApply.Enabled = SettingsFromForm() != _settings;

    private async Task ApplySettingsAsync()
    {
        if (!int.TryParse(textBoxPort.Text, out var port) || port is < 1 or > 65535)
        {
            MessageBox.Show(this, "Port must be a number 1-65535.", "Hammer-MCP", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var address = (comboBoxAdaptersAndAdresses.SelectedItem as AddressItem)?.Address ?? "127.0.0.1";
        var token = textBoxSecurityToken.Text.Trim();
        if (address != "127.0.0.1" && token.Length == 0)
        {
            token = NewToken();
            textBoxSecurityToken.Text = token;
            _log.Write("a security token was generated: it is required when listening beyond localhost");
        }

        _settings = KeepOpenCode(new AppSettings
        {
            Mode = comboBoxMCPMode.SelectedItem is McpMode m ? m : McpMode.Auto,
            BindAddress = address,
            Port = port,
            Token = token,
            SaveLogs = checkBoxSaveLogs.Checked,
            LogFolder = textBoxLogFolder.Text.Trim(),
            AskBeforeEdits = _settings.AskBeforeEdits,
        });
        _settings.Save();
        _logFile.Configure(_settings.SaveLogs ? _settings.EffectiveLogFolder : null);
        if (_settings.SaveLogs)
            _log.Write($"log file: {_logFile.PathFor(DateTime.Now)}");
        _adapter.Mode = _settings.Mode;
        _ = _adapter.PushStateAsync();
        UpdateApplyButton();
        _log.Write($"settings saved: {address}:{port}, mode {_settings.Mode}");

        if (_server is not null)
        {
            await StopServerAsync();
            await StartServerAsync();
        }
    }

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ---- logs / tray / helpers -------------------------------------------------------------------------------

    private void AppendLog(string line)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(line));
            return;
        }
        if (textBoxLiveLogs.TextLength > MaxLogChars)
            textBoxLiveLogs.Text = textBoxLiveLogs.Text[(MaxLogChars / 2)..];
        textBoxLiveLogs.AppendText(line + Environment.NewLine);
    }

    private void CopyText(string text, string what)
    {
        if (string.IsNullOrEmpty(text))
            return;
        Clipboard.SetText(text);
        _log.Write($"{what} copied to clipboard");
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_exiting || e.CloseReason != CloseReason.UserClosing)
            return;
        e.Cancel = true; // the close button hides to tray; File > Exit or the tray menu quits
        Hide();
        _tray.ShowBalloonTip(2000, "Hammer-MCP", "Still running in the tray.", ToolTipIcon.Info);
    }

    private async Task ExitAsync()
    {
        _exiting = true;
        await _adapter.DisconnectAsync();
        await StopServerAsync();
        _tray.Visible = false;
        _tray.Dispose();
        Close();
    }

    private static HammerRegistry LoadRegistry() =>
        HammerRegistry.LoadDefault(Path.Combine(AppContext.BaseDirectory, "registry", "hammers.json"));

    private static Icon LoadIcon(string name)
    {
        using var stream = typeof(FormMain).Assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"embedded icon {name} not found");
        return new Icon(stream);
    }
}
