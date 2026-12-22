using HammerMcp.Core.Agents;
using EpicMorg.VGUI.Avalonia.Controls;
using HammerMcp.Server;

namespace HammerMcp.App.Views;

/// <summary>The OpenCode tab: send the user's Hammer chat lines into an OpenCode session (wakes the agent there).</summary>
public partial class MainWindow
{
    private OpenCodeBridge? _openCode;

    private const string OpenCodeHelp =
        "When you write to the agent in Hammer (MCP > Chat, needs the adapter), the line also goes into your OpenCode "
        + "session as a message, so an agent that works in OpenCode answers without you switching windows. "
        + "If the agent is already waiting in wait_for_user, the line goes there instead.\n\n"
        + "OpenCode 2.x: the TUI talks to a background server, http://127.0.0.1:4096 by default (opencode service get). "
        + "\"opencode serve\" prints its password at start; for the background server set one with "
        + "\"opencode service set env OPENCODE_SERVER_PASSWORD <password>\" and \"opencode service restart\". "
        + "OpenCode 1.x: start it with --port 4096 (and OPENCODE_SERVER_PASSWORD if you want a password). "
        + "Session: empty = the session you used last. Test shows which session the lines go to.";

    private void InitOpenCodeTab()
    {
        _openCode = new OpenCodeBridge(_target.Control, _log);

        labelOpenCodeHelp.Text = OpenCodeHelp;
        ShowOpenCode(_settings);
        foreach (var c in new[] { textBoxOpenCodeUrl, textBoxOpenCodeUser, textBoxOpenCodePassword, textBoxOpenCodeSession })
            c.TextChanged += (_, _) => UpdateOpenCodeSave();
        checkBoxOpenCode.IsCheckedChanged += (_, _) => UpdateOpenCodeSave();
        buttonOpenCodeSave.Click += async (_, _) => await SaveOpenCodeAsync();
        buttonOpenCodeTest.Click += async (_, _) => await TestOpenCodeAsync();
        ApplyOpenCode();
    }

    private void ShowOpenCode(AppSettings s)
    {
        checkBoxOpenCode.IsChecked = s.OpenCodeEnabled;
        textBoxOpenCodeUrl.Text = s.OpenCodeUrl;
        textBoxOpenCodeUser.Text = s.OpenCodeUsername;
        textBoxOpenCodePassword.Text = s.OpenCodePassword;
        textBoxOpenCodeSession.Text = s.OpenCodeSession;
        UpdateOpenCodeSave();
    }

    private AppSettings OpenCodeFromForm() => _settings with
    {
        OpenCodeEnabled = checkBoxOpenCode.IsChecked == true,
        OpenCodeUrl = (textBoxOpenCodeUrl.Text ?? "").Trim(),
        OpenCodeUsername = (textBoxOpenCodeUser.Text ?? "").Trim(),
        OpenCodePassword = textBoxOpenCodePassword.Text ?? "",
        OpenCodeSession = (textBoxOpenCodeSession.Text ?? "").Trim(),
    };

    private void UpdateOpenCodeSave() => buttonOpenCodeSave.IsEnabled = OpenCodeFromForm() != _settings;

    private async Task SaveOpenCodeAsync()
    {
        var s = OpenCodeFromForm();
        if (s.OpenCodeEnabled && !Uri.TryCreate(s.OpenCodeUrl, UriKind.Absolute, out _))
        {
            await MessageAsync("Server URL must be like http://127.0.0.1:4096.", "Hammer-MCP");
            return;
        }
        if (s.OpenCodeEnabled && s.ToOpenCodeOptions().PasswordExposure() is { } exposure
            && await MessageAsync($"Warning: {exposure}.\n\nGo back and change it? No saves it anyway.", "Hammer-MCP: OpenCode",
                VguiMessageBoxButtons.YesNo) != VguiMessageBoxResult.No) // Enter, closing the box: not saved
            return;
        _settings = s;
        _settings.Save();
        ApplyOpenCode();
        UpdateOpenCodeSave();
        UpdateApplyButton();
    }

    private void ApplyOpenCode()
    {
        _openCode!.Options = _settings.OpenCodeEnabled ? _settings.ToOpenCodeOptions() : null;
        _log.Write(_settings.OpenCodeEnabled
            ? $"opencode bridge on: Hammer chat lines go to {_settings.OpenCodeUrl}"
              + (_settings.OpenCodeSession.Length > 0 ? $", session {_settings.OpenCodeSession}" : ", the most recent session")
            : "opencode bridge off");
    }

    private async Task TestOpenCodeAsync()
    {
        buttonOpenCodeTest.IsEnabled = false;
        labelOpenCodeResult.Text = "Connecting...";
        try
        {
            labelOpenCodeResult.Text = await OpenCodeBridge.TestAsync(OpenCodeFromForm().ToOpenCodeOptions());
        }
        catch (Exception e) when (e is OpenCodeException or HttpRequestException or TaskCanceledException
                                      or InvalidOperationException or UriFormatException or System.Text.Json.JsonException)
        {
            labelOpenCodeResult.Text = $"Failed: {e.Message}";
        }
        finally
        {
            buttonOpenCodeTest.IsEnabled = true;
        }
    }
}
