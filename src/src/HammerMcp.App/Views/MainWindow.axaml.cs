using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using EpicMorg.VGUI.Avalonia;
using EpicMorg.VGUI.Avalonia.Controls;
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

namespace HammerMcp.App.Views;

public partial class MainWindow : VguiWindow
{
    private const int MaxLogLines = 5000;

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
    private HammerBuild? _attachedBuild;
    private bool _adapterBusy;
    private readonly HammerRegistry _registry = LoadRegistry();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly TrayIcon _tray;
    private readonly NativeMenuItem _trayStartStop;
    private readonly WindowIcon _iconStarted = Assets.Icon("hammer-mcp-started.ico");
    private readonly WindowIcon _iconStopped = Assets.Icon("hammer-mcp-stopped.ico");
    private readonly ObservableCollection<MetaRow> _metaRows = [];
    private readonly ObservableCollection<string> _logLines = [];

    private readonly VmfSummaryCache _mapCache = new();
    private (int Pid, IImage? Icon)? _processIcon;

    private AppSettings _settings = AppSettings.Load();
    private WebApplication? _server;
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();
        Icon = _iconStopped;
        Title = $"Hammer MCP Server {AboutWindow.AppVersion}";

        listMetaInfo.ItemsSource = _metaRows;
        listLogs.ItemsSource = _logLines;

        _trayStartStop = MenuItem("Start server", () => _ = ToggleServerAsync());
        var copyConfig = new NativeMenuItem("Copy client config") { Menu = new NativeMenu() };
        foreach (var (client, text) in ClientConfigs.All)
            copyConfig.Menu.Items.Add(MenuItem(client, () => CopyText(text(_settings.ToServerOptions()), $"{client} config")));
        var trayMenu = new NativeMenu();
        trayMenu.Items.Add(MenuItem("Show", ShowFromTray));
        trayMenu.Items.Add(_trayStartStop);
        trayMenu.Items.Add(copyConfig);
        trayMenu.Items.Add(new NativeMenuItemSeparator());
        trayMenu.Items.Add(MenuItem("Exit", () => _ = ExitAsync()));
        _tray = new TrayIcon { Icon = _iconStopped, ToolTipText = "Hammer-MCP (stopped)", Menu = trayMenu, IsVisible = true };
        _tray.Clicked += (_, _) => ShowFromTray();
        TrayIcon.SetIcons(Application.Current!, [_tray]);

        _log.Line += AppendLog;
        _log.Line += _logFile.Write;
        _logFile.Failed += message => _log.Write(message);
        _logFile.Configure(_settings.SaveLogs ? _settings.EffectiveLogFolder : null);
        _log.Line += _target.Control.Remember;
        _adapter = new AdapterLink(_target, _log, _registry) { Mode = _settings.Mode };
        _target.Adapter = _adapter;
        _adapter.Changed += () => Dispatcher.UIThread.Post(RefreshAttached);
        _target.Control.Changed += () => _ = _adapter.PushStateAsync();
        _target.Changes.Changed += () =>
        {
            _ = _adapter.PushStateAsync();
            Dispatcher.UIThread.Post(UpdatePendingUi);
        };
        _target.Changes.Arrived += change =>
        {
            _log.Write($"waiting for your approval: {change.Id} {change.Text}");
            _ = _adapter.NotifyAsync($"the agent wants to: {change.Text} - MCP > Pending changes, or the Hammer-MCP window");
            Dispatcher.UIThread.Post(ShowPending); // comes up on top of Hammer
        };
        _target.Changes.Decided += change =>
            _log.Write($"{change.State.ToString().ToLowerInvariant()}: {change.Id} {change.Text}{(string.IsNullOrEmpty(change.Result) ? "" : $" -> {change.Result}")}");
        WireEvents();
        // like WinForms: an error in one handler is reported, the program goes on
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            _log.Write($"unexpected error: {e.Exception}");
            e.Handled = true;
        };
        InitOpenCodeTab();
        FillThemeMenu();
        FillAddresses();
        comboBoxMCPMode.ItemsSource = Enum.GetValues<McpMode>();
        ShowSettings(_settings);
        checkBoxAskEdits.IsChecked = _settings.AskBeforeEdits;
        UpdateApplyButton();
        RefreshProcessList();
        UpdateAttachUi();
        _log.Write($"registry: {_registry.Builds.Count} known Hammer builds");
        if (_settings.LostSecrets.Count > 0)
            _log.Write($"settings: {string.Join(" and ", _settings.LostSecrets)} could not be decrypted (settings.json from another Windows user or machine) - set a new one"
                       + (_settings.LostSecrets.Contains("the server token") ? " (Settings tab: Generate, then copy the client config again); beyond localhost the server will not start without a token" : ""));
    }

    private static NativeMenuItem MenuItem(string text, Action click)
    {
        var item = new NativeMenuItem(text);
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>View > Theme: the VGUI schemes; applied and saved right away.</summary>
    private void FillThemeMenu()
    {
        App.ApplyScheme(_settings.VguiScheme);
        foreach (var scheme in Enum.GetValues<VguiScheme>())
        {
            var item = new MenuItem
            {
                Header = scheme.ToString(), ToggleType = MenuItemToggleType.Radio, GroupName = "theme",
                IsChecked = scheme == _settings.VguiScheme,
            };
            item.Click += (_, _) =>
            {
                item.IsChecked = true;
                App.ApplyScheme(scheme);
                if (_settings.VguiScheme == scheme)
                    return;
                _settings = _settings with { Theme = scheme.ToString() };
                _settings.Save();
            };
            menuTheme.Items.Add(item);
        }
    }

    private Task<VguiMessageBoxResult> MessageAsync(string text, string title, VguiMessageBoxButtons buttons = VguiMessageBoxButtons.Ok) =>
        VguiMessageBox.ShowAsync(IsVisible ? this : null, text, title, buttons); // a window hidden in the tray cannot own a dialog

    private void WireEvents()
    {
        buttonServerStartStop.Click += async (_, _) => await ToggleServerAsync();
        buttonAttachOrDetach.Click += (_, _) => ToggleAttach();
        buttonAdapter.Click += async (_, _) => await ToggleAdapterAsync();
        checkBoxAskEdits.IsCheckedChanged += (_, _) =>
        {
            _target.Changes.AskUser = AskEdits;
            if (_settings.AskBeforeEdits != AskEdits)
            {
                _settings = _settings with { AskBeforeEdits = AskEdits };
                _settings.Save(); // a runtime switch, not a Settings-tab field: saved right away, no Apply
            }
            _log.Write(AskEdits
                ? "approval mode on: the agent's edits wait for you (Pending changes)"
                : "approval mode off: the agent's edits run right away");
        };
        buttonPending.Click += (_, _) => ShowPending();
        checkBoxShowProcess.IsCheckedChanged += (_, _) => RefreshProcessList();
        comboBoxProcessList.DropDownOpened += (_, _) => RefreshProcessList();
        comboBoxMCPMode.SelectionChanged += (_, _) =>
            labelModeHelp.Text = comboBoxMCPMode.SelectedItem is McpMode m ? ModeHelp[m] : "";
        buttonGenerateSecurityToken.Click += (_, _) => textBoxSecurityToken.Text = NewToken();
        buttonCopySecurityToken.Click += (_, _) => CopyText(textBoxSecurityToken.Text, "token");
        buttonApply.Click += async (_, _) => await ApplySettingsAsync();
        buttonReset.Click += (_, _) => ShowSettings(new AppSettings());
        comboBoxMCPMode.SelectionChanged += (_, _) => UpdateApplyButton();
        comboBoxAdaptersAndAdresses.SelectionChanged += (_, _) => UpdateApplyButton();
        textBoxPort.TextChanged += (_, _) => UpdateApplyButton();
        textBoxSecurityToken.TextChanged += (_, _) => UpdateApplyButton();
        checkBoxSaveLogs.IsCheckedChanged += (_, _) => UpdateApplyButton();
        textBoxLogFolder.TextChanged += (_, _) => UpdateApplyButton();
        buttonBrowseLogFolder.Click += async (_, _) => await BrowseLogFolderAsync();
        buttonOpenLogFolder.Click += async (_, _) => await OpenLogFolderAsync();
        menuExit.Click += async (_, _) => await ExitAsync();
        menuAbout.Click += async (_, _) => await new AboutWindow { Icon = Icon }.ShowDialog(this);
        menuCopyValue.Click += (_, _) => CopyRows(r => r.Value, selectedOnly: true);
        menuCopyRow.Click += (_, _) => CopyRows(r => $"{r.Key}: {r.Value}", selectedOnly: true);
        menuCopyAll.Click += (_, _) => CopyRows(r => $"{r.Key}: {r.Value}", selectedOnly: false);
        listMetaInfo.KeyDown += (_, e) => OnCopyKey(e, () => CopyRows(r => r.Value, selectedOnly: true));
        menuCopyLog.Click += (_, _) => CopyLog(selectedOnly: true);
        menuCopyLogAll.Click += (_, _) => CopyLog(selectedOnly: false);
        listLogs.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                listLogs.Selection.Clear(); // the log follows new lines again
                ScrollLog();
                e.Handled = true;
            }
            OnCopyKey(e, () => CopyLog(selectedOnly: true));
        };
        tabControl.SelectionChanged += (_, _) => Dispatcher.UIThread.Post(ScrollLog, DispatcherPriority.Background);
        _refreshTimer.Tick += (_, _) => RefreshAttached();
    }

    private bool AskEdits => checkBoxAskEdits.IsChecked == true;

    private static void OnCopyKey(KeyEventArgs e, Action copy)
    {
        if (e.Key != Key.C || e.KeyModifiers != KeyModifiers.Control)
            return;
        copy();
        e.Handled = true;
    }

    private void CopyRows(Func<MetaRow, string> text, bool selectedOnly) =>
        SetClipboard(string.Join(Environment.NewLine, _metaRows.Where(r => !selectedOnly || r == listMetaInfo.SelectedItem).Select(text)));

    private void CopyLog(bool selectedOnly)
    {
        var selected = listLogs.Selection.SelectedIndexes.ToHashSet(); // by index: equal lines are different lines
        SetClipboard(string.Join(Environment.NewLine, _logLines.Where((_, i) => !selectedOnly || selected.Contains(i))));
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
        var items = HammerProcess.List(checkBoxShowProcess.IsChecked == true).Select(p => new ProcessItem(p)).ToArray();
        comboBoxProcessList.ItemsSource = items;
        comboBoxProcessList.SelectedItem = items.FirstOrDefault(i => i.Process.ProcessId == selectedPid) ?? items.FirstOrDefault();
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
        buttonAttachOrDetach.Content = attached ? "Detach" : "Attach";
        comboBoxProcessList.IsEnabled = !attached;
        checkBoxShowProcess.IsEnabled = !attached;
        groupBoxMetaInfo.IsEnabled = attached;
        _refreshTimer.IsEnabled = attached;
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
            _metaRows.Clear();
            SetStatus("Process not selected", Assets.Warning);
            return;
        }

        var process = HammerProcess.Refresh(pid);
        if (process is null)
        {
            _log.Write($"process {pid} exited - detached");
            _target.Detach();
            UpdateAttachUi();
            SetStatus($"Process {pid} exited", Assets.Deny);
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
                _target.Control.Paused ? Assets.Warning : Assets.Ok);
        }
        else if (process.HasShellChannel)
            SetStatus($"Attached to {who}, shell channel OK", Assets.Ok);
        else if (process.IsSource2)
            SetStatus($"Attached to {who}: Source 2 Hammer - open maps, select entities, read the map; no edits",
                Assets.Warning);
        else if (dll is not null || process.IsKnownEditorName)
        {
            string adapterHint = "";
            if (build is { Memory.Count: > 0, InjectAdapter: not null })
                adapterHint = build.Memory.ContainsKey("doc.views") ? "; adapter: live selection, camera" : "; adapter: live selection";
            SetStatus($"Attached to {who}: no shell channel - read-only + menu{adapterHint}", Assets.Warning);
        }
        else
            SetStatus($"Attached to {who}: not a Hammer editor", Assets.Deny);
        ShowMetaInfo(process, build, dll);
        UpdateAdapterButton(process);
    }

    // ---- approval mode -----------------------------------------------------------------------------------------

    private PendingWindow? _pendingForm;

    private void ShowPending()
    {
        _pendingForm ??= new PendingWindow(_target.Changes) { Icon = _iconStarted };
        _pendingForm.Popup();
    }

    private void UpdatePendingUi()
    {
        var n = _target.Changes.Count;
        buttonPending.Content = $"Pending changes ({n})...";
        buttonPending.FontWeight = n > 0 ? FontWeight.Bold : FontWeight.Normal;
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
        buttonAdapter.Content = connected ? "Disconnect adapter" : "Connect adapter";
        buttonAdapter.IsEnabled = !_adapterBusy && (connected || blocked is null);
        ToolTip.SetTip(buttonAdapter, connected
            ? "Unload the adapter from Hammer (its MCP menu disappears; Hammer keeps running)"
            : blocked ?? "Inject the Hammer-MCP adapter into this Hammer: adds an MCP menu (pause the agent, chat with the agent, activity log, pending changes)");
    }

    private async Task ToggleAdapterAsync()
    {
        _adapterBusy = true;
        buttonAdapter.IsEnabled = false;
        try
        {
            if (_adapter.Connected)
            {
                await _adapter.DisconnectAsync();
                return;
            }
            var result = await _adapter.ConnectAsync(_attachedBuild);
            if (!_adapter.Connected)
                await MessageAsync(result, "Hammer-MCP: adapter");
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            _log.Write($"adapter: {e.Message}");
            await MessageAsync(e.Message, "Hammer-MCP: adapter");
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
        image ??= _server is not null ? Assets.Green : Assets.Red;
        if (!ReferenceEquals(imageProcess.Source, image))
            imageProcess.Source = image;
    }

    private static IImage? ExtractExeIcon(string exePath)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractIcon(exePath, 0, 48);
            if (icon is null)
                return null;
            using var bitmap = icon.ToBitmap();
            using var png = new MemoryStream();
            bitmap.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            png.Position = 0;
            return new Bitmap(png);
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

        if (_metaRows.Count != rows.Count)
        {
            _metaRows.Clear();
            foreach (var (key, value) in rows)
                _metaRows.Add(new MetaRow { Key = key, Value = value ?? "-" });
            return;
        }
        for (var i = 0; i < rows.Count; i++) // in place: keeps the selected row
        {
            _metaRows[i].Key = rows[i].Key;
            _metaRows[i].Value = rows[i].Value ?? "-";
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

    private void SetStatus(string text, IImage icon)
    {
        labelStatus.Text = text;
        ToolTip.SetTip(labelStatus, text); // the label is clipped to the window width
        imageStatus.Source = icon;
    }

    // ---- server ----------------------------------------------------------------------------------------------

    /// <summary>Start needs an attached Hammer; Stop is always available.</summary>
    private void UpdateStartButton()
    {
        var canToggle = _server is not null || _target.AttachedPid is not null;
        buttonServerStartStop.IsEnabled = canToggle;
        _trayStartStop.IsEnabled = canToggle;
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
        buttonServerStartStop.IsEnabled = false;
        _trayStartStop.IsEnabled = false;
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
            await MessageAsync(e.Message, "Hammer-MCP: server failed to start");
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
        buttonServerStartStop.Content = started ? "Stop" : "Start";
        _trayStartStop.Header = started ? "Stop server" : "Start server";
        _tray.Icon = started ? _iconStarted : _iconStopped;
        ClearValue(TitleIconProperty); // VguiWindow copies Icon to the title bar only while this is unset
        Icon = started ? _iconStarted : _iconStopped;
        var text = started ? $"Hammer-MCP {running!.Url}" : "Hammer-MCP (stopped)";
        _tray.ToolTipText = text;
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
        foreach (var item in items)
            comboBoxAdaptersAndAdresses.Items.Add(item);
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
        checkBoxSaveLogs.IsChecked = settings.SaveLogs;
        textBoxLogFolder.PlaceholderText = AppSettings.DefaultLogFolder;
        textBoxLogFolder.Text = settings.LogFolder;
    }

    /// <summary>The log folder as typed on the Settings tab (empty = the default one).</summary>
    private string FormLogFolder() =>
        string.IsNullOrWhiteSpace(textBoxLogFolder.Text) ? AppSettings.DefaultLogFolder : textBoxLogFolder.Text.Trim();

    private async Task BrowseLogFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Folder for Hammer-MCP log files",
            SuggestedStartLocation = Directory.Exists(FormLogFolder()) ? await StorageProvider.TryGetFolderFromPathAsync(FormLogFolder()) : null,
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            textBoxLogFolder.Text = path;
    }

    private async Task OpenLogFolderAsync()
    {
        var folder = FormLogFolder();
        try
        {
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            await MessageAsync($"Cannot open {folder}: {e.Message}", "Hammer-MCP");
        }
    }

    /// <summary>The saved settings with what the Settings tab shows now (port 0 if not a number); the other tabs save themselves.</summary>
    private AppSettings SettingsFromForm() => _settings with
    {
        Mode = comboBoxMCPMode.SelectedItem is McpMode m ? m : McpMode.Auto,
        BindAddress = (comboBoxAdaptersAndAdresses.SelectedItem as AddressItem)?.Address ?? "127.0.0.1",
        Port = int.TryParse(textBoxPort.Text, out var port) ? port : 0,
        Token = (textBoxSecurityToken.Text ?? "").Trim(),
        SaveLogs = checkBoxSaveLogs.IsChecked == true,
        LogFolder = (textBoxLogFolder.Text ?? "").Trim(),
    };

    /// <summary>Apply is enabled only when the form differs from the saved settings.</summary>
    private void UpdateApplyButton() => buttonApply.IsEnabled = SettingsFromForm() != _settings;

    private async Task ApplySettingsAsync()
    {
        if (!int.TryParse(textBoxPort.Text, out var port) || port is < 1 or > 65535)
        {
            await MessageAsync("Port must be a number 1-65535.", "Hammer-MCP");
            return;
        }
        var settings = SettingsFromForm();
        if (settings.BindAddress != "127.0.0.1" && settings.Token.Length == 0)
        {
            settings = settings with { Token = NewToken() };
            textBoxSecurityToken.Text = settings.Token;
            _log.Write("a security token was generated: it is required when listening beyond localhost");
        }

        _settings = settings;
        _settings.Save();
        _logFile.Configure(_settings.SaveLogs ? _settings.EffectiveLogFolder : null);
        if (_settings.SaveLogs)
            _log.Write($"log file: {_logFile.PathFor(DateTime.Now)}");
        _adapter.Mode = _settings.Mode;
        _ = _adapter.PushStateAsync();
        UpdateApplyButton();
        _log.Write($"settings saved: {_settings.BindAddress}:{_settings.Port}, mode {_settings.Mode}");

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
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendLog(line));
            return;
        }
        while (_logLines.Count >= MaxLogLines)
            _logLines.RemoveAt(0);
        _logLines.Add(line);
        ScrollLog();
    }

    /// <summary>Follow the log, unless the user has selected something in it.</summary>
    private void ScrollLog()
    {
        if (_logLines.Count > 0 && listLogs.SelectedIndex < 0)
            listLogs.ScrollIntoView(_logLines.Count - 1);
    }

    private void CopyText(string? text, string what)
    {
        if (string.IsNullOrEmpty(text))
            return;
        SetClipboard(text);
        _log.Write($"{what} copied to clipboard");
    }

    private async void SetClipboard(string text)
    {
        try
        {
            if (text.Length > 0 && Clipboard is { } clipboard)
                await clipboard.SetTextAsync(text);
        }
        catch (Exception e) // another program holds the clipboard
        {
            _log.Write($"clipboard: {e.Message}");
        }
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_exiting || e.CloseReason != WindowCloseReason.WindowClosing)
            return;
        e.Cancel = true; // the close button hides to tray; File > Exit or the tray menu quits
        Hide();
        _log.Write("window closed: still running in the tray (File > Exit quits)");
    }

    private async Task ExitAsync()
    {
        if (_exiting)
            return;
        _exiting = true;
        try
        {
            try { await _adapter.DisconnectAsync(); }
            finally { await StopServerAsync(); }
        }
        catch (Exception e)
        {
            _log.Write($"exit: {e.Message}"); // a failed clean-up must not keep the program alive
        }
        _tray.IsVisible = false;
        _tray.Dispose();
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    private static HammerRegistry LoadRegistry() =>
        HammerRegistry.LoadDefault(Path.Combine(AppContext.BaseDirectory, "registry", "hammers.json"));
}
