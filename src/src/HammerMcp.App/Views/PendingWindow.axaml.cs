using Avalonia.Controls;
using Avalonia.Threading;
using EpicMorg.VGUI.Avalonia.Controls;
using HammerMcp.Server;

namespace HammerMcp.App.Views;

/// <summary>A change in the list; <see cref="Ticked"/> is what "Apply selected" takes.</summary>
public sealed class PendingRow
{
    public required string Id { get; init; }
    public required string Asked { get; init; }
    public required string Text { get; init; }
    public bool Ticked { get; set; } = true;
}

/// <summary>
/// Approval mode: the agent's changes waiting for the user. Tick some and Apply selected, or Apply all / Reject all.
/// Opens by itself when a change arrives; the agent's tool call waits (up to 2 minutes) for the decision.
/// </summary>
public partial class PendingWindow : VguiWindow
{
    private readonly PendingChanges _changes;
    private List<PendingRow> _rows = [];

    /// <summary>For the XAML previewer only.</summary>
    public PendingWindow() : this(new PendingChanges()) { }

    internal PendingWindow(PendingChanges changes)
    {
        InitializeComponent();
        _changes = changes;
        buttonApplySelected.Click += (_, _) => ApplyTicked();
        buttonApplyAll.Click += (_, _) => _changes.ApplyAll();
        buttonRejectAll.Click += (_, _) => _changes.RejectAll();
        buttonClose.Click += (_, _) => Hide();
        _changes.Changed += () => Dispatcher.UIThread.Post(Fill);
        Fill();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.CloseReason != WindowCloseReason.WindowClosing)
            return;
        e.Cancel = true; // keep the window (and what is ticked) for the next change
        Hide();
    }

    /// <summary>Apply the ticked changes; the unticked ones keep waiting.</summary>
    private void ApplyTicked()
    {
        var ticked = _rows.Where(r => r.Ticked).Select(r => r.Id).ToList();
        if (ticked.Count > 0)
            _changes.Decide(ticked, []);
    }

    private void Fill()
    {
        // new changes come in ticked; the user's unticking is kept
        var unticked = _rows.Where(r => !r.Ticked).Select(r => r.Id).ToHashSet();
        _rows = [.. _changes.Pending().Select(c => new PendingRow
        {
            Id = c.Id, Asked = c.Asked.ToString("HH:mm:ss"), Text = c.Text, Ticked = !unticked.Contains(c.Id),
        })];
        listChanges.ItemsSource = _rows;
        buttonApplySelected.IsEnabled = buttonApplyAll.IsEnabled = buttonRejectAll.IsEnabled = _rows.Count > 0;
        Title = _rows.Count > 0 ? $"Hammer-MCP: pending changes ({_rows.Count})" : "Hammer-MCP: no pending changes";
    }

    /// <summary>Brings the window up when a change arrives, above Hammer.</summary>
    public void Popup()
    {
        Fill();
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Topmost = true;
        Topmost = false;
    }
}
