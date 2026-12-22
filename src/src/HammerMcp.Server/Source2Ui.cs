using System.Runtime.Versioning;
using System.Windows.Automation;
using HammerMcp.Shell;

namespace HammerMcp.Server;

/// <summary>
/// Source 2 Hammer (Qt) read through Windows UI Automation - the fallback channel: what is selected, the undo list and
/// message windows. Reads only, except closing a message window that has a single button. Elements are found by Qt class
/// name, never by caption: captions follow the user's language.
/// </summary>
[SupportedOSPlatform("windows")]
public static class Source2Ui
{
    public sealed record Selection(string ClassName, string TargetName);

    /// <summary>A window with a text and buttons. <paramref name="Closable"/>: it has one button only, so there is nothing to decide.</summary>
    public sealed record Message(string Title, string Text, IReadOnlyList<string> Buttons, bool Closable);

    public sealed record State(Selection? Selected, IReadOnlyList<string> UndoHistory, IReadOnlyList<Message> Messages, string? Problem);

    private static PropertyCondition Class(string name) => new(AutomationElement.ClassNameProperty, name);

    private static PropertyCondition Type(ControlType type) => new(AutomationElement.ControlTypeProperty, type);

    /// <summary>
    /// Selection, undo history and message windows. An unfocused game sleeps between frames and answers about one element
    /// per frame, so only the docks needed are searched (they are direct children of Hammer's window), not the whole tree.
    /// </summary>
    public static State Read(int pid, bool undoHistory = true)
    {
        var messages = new List<Message>();
        Selection? selected = null;
        List<string> undo = [];
        string? problem = null;
        foreach (var (hwnd, title) in HammerProcess.TopWindows(pid, "Qt"))
        {
            try
            {
                var window = AutomationElement.FromHandle(hwnd);
                if (AsMessage(window, title) is { } message)
                {
                    messages.Add(message.Info);
                    continue;
                }
                if (window.FindFirst(TreeScope.Children, Class("CQHammerObjectPropertyDockWidget")) is { } dock)
                    selected = ReadSelection(dock);
                if (undoHistory && window.FindFirst(TreeScope.Children, Class("CQHammerUndoHistoryDockWidget")) is { } undoDock &&
                    undoDock.FindFirst(TreeScope.Descendants, Class("CQUndoListWidget")) is { } list)
                    undo = [.. list.FindAll(TreeScope.Children, Type(ControlType.DataItem)).Cast<AutomationElement>()
                        .Select(e => e.Current.Name).Where(n => n.Length > 0)];
            }
            catch (Exception e) when (IsUiaFailure(e))
            {
                problem = $"'{title}' could not be read: {e.Message}";
            }
        }
        return new(selected, undo, messages, problem);
    }

    /// <summary>Presses the only button of the first message window; null if there is none.</summary>
    public static Message? CloseMessage(int pid)
    {
        foreach (var (hwnd, title) in HammerProcess.TopWindows(pid, "Qt"))
        {
            try
            {
                if (AsMessage(AutomationElement.FromHandle(hwnd), title) is { Info.Closable: true } message &&
                    message.Buttons[0].TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
                {
                    ((InvokePattern)invoke).Invoke();
                    return message.Info;
                }
            }
            catch (Exception e) when (IsUiaFailure(e))
            {
                // the window went away or does not answer: try the next one
            }
        }
        return null;
    }

    /// <summary>A Qt message box: a button box directly in the window. Editor windows keep theirs deeper, if any.</summary>
    private static (Message Info, List<AutomationElement> Buttons)? AsMessage(AutomationElement window, string title)
    {
        if (window.FindFirst(TreeScope.Children, Class("QDialogButtonBox")) is not { } box)
            return null;
        var buttons = box.FindAll(TreeScope.Children, Type(ControlType.Button)).Cast<AutomationElement>().ToList();
        var text = string.Join("\n", window.FindAll(TreeScope.Children, Type(ControlType.Text)).Cast<AutomationElement>()
            .Select(e => e.Current.Name).Where(n => n.Length > 0));
        return (new(title, text, [.. buttons.Select(b => b.Current.Name)], buttons.Count == 1), buttons);
    }

    private static Selection? ReadSelection(AutomationElement dock)
    {
        var name = Value(dock, "CQEntityClassComboBox");
        return string.IsNullOrEmpty(name) ? null : new(name, Value(dock, "CQEntityNameCombo") ?? "");
    }

    private static string? Value(AutomationElement parent, string className) =>
        parent.FindFirst(TreeScope.Descendants, Class(className)) is { } e && e.TryGetCurrentPattern(ValuePattern.Pattern, out var p)
            ? ((ValuePattern)p).Current.Value
            : null;

    private static bool IsUiaFailure(Exception e) =>
        e is ElementNotAvailableException or ElementNotEnabledException or InvalidOperationException or TimeoutException
            or System.Runtime.InteropServices.COMException;
}
