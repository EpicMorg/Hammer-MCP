using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HammerMcp.Shell;
using Interop.UIAutomationClient;

namespace HammerMcp.Server;

/// <summary>
/// Source 2 Hammer (Qt) read through Windows UI Automation - the fallback channel: what is selected, the undo list and
/// message windows. Reads only, except closing a message window that has a single button. Elements are found by Qt class
/// name, never by caption: captions follow the user's language. Uses the UI Automation COM API that is part of Windows
/// (System.Windows.Automation would add the whole WPF runtime, about 60 MB, to the release).
/// </summary>
[SupportedOSPlatform("windows")]
public static class Source2Ui
{
    public sealed record Selection(string ClassName, string TargetName);

    /// <summary>A window with a text and buttons. <paramref name="Closable"/>: it has one button only, so there is nothing to decide.</summary>
    public sealed record Message(string Title, string Text, IReadOnlyList<string> Buttons, bool Closable);

    public sealed record State(Selection? Selected, IReadOnlyList<string> UndoHistory, IReadOnlyList<Message> Messages, string? Problem);

    // UIAutomationClient.h
    private const int ControlTypeProperty = 30003, ClassNameProperty = 30012;
    private const int InvokePattern = 10000, ValuePattern = 10002;
    private const int Button = 50000, Text = 50020, DataItem = 50029;

    private static readonly IUIAutomation Uia = new CUIAutomation();

    private static IUIAutomationElement? First(IUIAutomationElement parent, TreeScope scope, string className) =>
        parent.FindFirst(scope, Uia.CreatePropertyCondition(ClassNameProperty, className));

    private static List<IUIAutomationElement> All(IUIAutomationElement parent, TreeScope scope, int controlType)
    {
        var found = parent.FindAll(scope, Uia.CreatePropertyCondition(ControlTypeProperty, controlType));
        return [.. Enumerable.Range(0, found?.Length ?? 0).Select(i => found!.GetElement(i))];
    }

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
                var window = Uia.ElementFromHandle(hwnd);
                if (AsMessage(window, title) is { } message)
                {
                    messages.Add(message.Info);
                    continue;
                }
                if (First(window, TreeScope.TreeScope_Children, "CQHammerObjectPropertyDockWidget") is { } dock)
                    selected = ReadSelection(dock);
                if (undoHistory && First(window, TreeScope.TreeScope_Children, "CQHammerUndoHistoryDockWidget") is { } undoDock &&
                    First(undoDock, TreeScope.TreeScope_Descendants, "CQUndoListWidget") is { } list)
                    undo = Names(All(list, TreeScope.TreeScope_Children, DataItem));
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
                if (AsMessage(Uia.ElementFromHandle(hwnd), title) is { Info.Closable: true } message &&
                    message.Buttons[0].GetCurrentPattern(InvokePattern) is IUIAutomationInvokePattern invoke)
                {
                    invoke.Invoke();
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
    private static (Message Info, List<IUIAutomationElement> Buttons)? AsMessage(IUIAutomationElement window, string title)
    {
        if (First(window, TreeScope.TreeScope_Children, "QDialogButtonBox") is not { } box)
            return null;
        var buttons = All(box, TreeScope.TreeScope_Children, Button);
        var text = string.Join("\n", Names(All(window, TreeScope.TreeScope_Children, Text)));
        return (new(title, text, [.. buttons.Select(b => b.CurrentName ?? "")], buttons.Count == 1), buttons);
    }

    private static Selection? ReadSelection(IUIAutomationElement dock)
    {
        var name = Value(dock, "CQEntityClassComboBox");
        return string.IsNullOrEmpty(name) ? null : new(name, Value(dock, "CQEntityNameCombo") ?? "");
    }

    private static string? Value(IUIAutomationElement parent, string className) =>
        (First(parent, TreeScope.TreeScope_Descendants, className)?.GetCurrentPattern(ValuePattern) as IUIAutomationValuePattern)?.CurrentValue;

    private static List<string> Names(IEnumerable<IUIAutomationElement> elements) =>
        [.. elements.Select(e => e.CurrentName).Where(n => !string.IsNullOrEmpty(n))];

    /// <summary>COM errors, some of which .NET maps to other types (time-out, element gone).</summary>
    private static bool IsUiaFailure(Exception e) =>
        e is COMException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or ArgumentException;
}
