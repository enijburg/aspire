using System.Diagnostics;
using System.Runtime.Versioning;
using System.Windows.Automation;
using static Aspire.Hosting.Ssms.WindowsUiAutomation;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal sealed class SsmsConnectionDialog(WindowsUiAutomation ui, SsmsConnectionTarget target) : IDisposable
{
    private AutomationElement? _dialog;
    private AutomationElement? _passwordField;
    private bool _passwordWritten;
    private bool _connectInvoked;

    public void Prepare(CancellationToken token)
    {
        bool requested = false;
        var readyClock = new Stopwatch();
        _dialog = Wait(() =>
        {
            var existing = FindConnectDialog();
            if (existing is not null)
                return existing;

            if (!requested)
            {
                var button = Unique(
                    ui.ProcessElements(ControlType.Button).Where(element => IsLabel(element, "Connect Object Explorer...")),
                    "Object Explorer connection command");
                if (button is { Current.IsEnabled: true }
                    && button.TryGetCurrentPattern(InvokePattern.Pattern, out _))
                {
                    if (!readyClock.IsRunning)
                        readyClock.Start();

                    if (readyClock.Elapsed >= TimeSpan.FromMilliseconds(500))
                    {
                        ui.Check(token);
                        // The built-in startup dialog can appear while polling
                        // the Object Explorer command. Prefer it if it exists.
                        if (FindConnectDialog() is { } startupDialog)
                            return startupDialog;
                        ui.Invoke(button, token);
                        requested = true;
                    }
                }
                else
                {
                    readyClock.Reset();
                }
            }

            return null;
        }, token);

        // The window can appear before its controls are enabled. Selecting
        // authentication can also rebuild the login and password controls.
        var authentication = WaitInDialog(window =>
            ui.FindReadyCombo(window, "Authentication", IsSqlAuthentication), token);
        ui.SelectOption(authentication, IsSqlAuthentication, token, retryStale: true);

        SetText("Server Name", target.ServerName, token);
        SetText("User Name", target.Login, token);
        SetText("Database Name", target.DatabaseName, token);
        var encryption = WaitInDialog(window =>
            ui.FindReadyCombo(window, "Encryption", MatchesEncryption), token);
        ui.SelectOption(encryption, MatchesEncryption, token, retryStale: true);
        SetCheckBox("Trust Server Certificate", target.TrustServerCertificate, token);
        SetCheckBox("Remember Password", false, token);

        // The password provider and Connect button may materialize after the
        // non-secret settings. Do not fetch the secret until both are present.
        _ = WaitInDialog(FindReadyPassword, token);
        _ = WaitInDialog(window => FindConnectButton(window, requireEnabled: false), token);
        ValidatePreparedDialog(token);
    }

    public void ValidatePreparedDialog(CancellationToken token)
    {
        ui.Check(token);
        // Before touching a credential, inspect every window in the
        // launched process so a nested competing dialog cannot be missed.
        var window = CurrentDialog(exhaustive: true);
        if (!target.MatchesEndpoint(ui.ReadText(window, "Server Name"))
            || !string.Equals(ui.ReadText(window, "User Name"), target.Login, StringComparison.Ordinal)
            || !string.Equals(ui.ReadText(window, "Database Name"), target.DatabaseName, StringComparison.Ordinal)
            || !IsSqlAuthentication(ReadSelection(ui.Required(window, ControlType.ComboBox, "Authentication")))
            || !MatchesEncryption(ReadSelection(ui.Required(window, ControlType.ComboBox, "Encryption")))
            || ReadCheckBox(window, "Trust Server Certificate") != target.TrustServerCertificate
            || ReadCheckBox(window, "Remember Password"))
            throw new SsmsUiAutomationException("The SSMS connection settings changed or could not be verified. Finish manually.");

        _ = FindPassword(window);
        _ = FindConnectButton(window, requireEnabled: false)
            ?? throw new SsmsUiAutomationException("The SSMS Connect button is unavailable.");
    }

    public void Submit(string password, CancellationToken token)
    {
        if (_passwordWritten || _connectInvoked)
            throw new SsmsUiAutomationException("The SSMS credential submission has already been attempted.");

        ValidatePreparedDialog(token);
        // A restored existing connection is not proof of this request's successful login.
        if (ui.ProcessElements(ControlType.TreeItem).Any(element => target.MatchesObjectExplorerIdentity(element.Current.Name)))
            throw new SsmsUiAutomationException("The selected server is already present in the launched SSMS session. Finish manually.");

        var window = CurrentDialog();
        var field = FindPassword(window);
        ui.Check(token);
        ui.AssertOwned(field);
        _passwordField = field;
        // Do not read the password field's value, even for validation.
        // Mark before calling the provider, since an exception need not mean no write occurred.
        var passwordValue = WritableValue(field);
        token.ThrowIfCancellationRequested();
        if (!field.Current.IsPassword || field.Current.IsOffscreen)
            throw new SsmsUiAutomationException("The verified SSMS password field changed before credential entry.");

        token.ThrowIfCancellationRequested();
        _passwordWritten = true;
        passwordValue.SetValue(password);

        var button = Wait(() =>
        {
            var verified = CurrentDialog();
            return FindConnectButton(verified, requireEnabled: true);
        }, token);

        ValidatePreparedDialog(token);
        if (!Automation.Compare(field, FindPassword(CurrentDialog())))
            throw new SsmsUiAutomationException("The SSMS password field changed after submission. Finish manually.");

        var currentButton = FindConnectButton(CurrentDialog(), requireEnabled: true)
            ?? throw new SsmsUiAutomationException("The SSMS Connect button is no longer available.");
        if (!Automation.Compare(button, currentButton))
            throw new SsmsUiAutomationException("The SSMS Connect button changed after credential entry. Finish manually.");

        ui.Check(token);
        ui.Invoke(currentButton, token, beforeInvoke: () => _connectInvoked = true);
        _passwordField = null;
    }

    private AutomationElement CurrentDialog(bool exhaustive = false) =>
        FindCurrentDialog(exhaustive)
            ?? throw new SsmsUiAutomationException("The SSMS connection dialog is no longer available. Finish manually.");

    private AutomationElement? FindCurrentDialog(bool exhaustive = false)
    {
        var expected = _dialog
            ?? throw new SsmsUiAutomationException("No SSMS connection dialog is prepared.");
        var current = FindConnectDialog(exhaustive);
        if (current is null)
            return null;

        // Never adopt a different dialog, even before password submission.
        if (!Automation.Compare(expected, current))
            throw new SsmsUiAutomationException("The SSMS connection dialog changed. Finish manually.");
        ui.AssertOwned(current);
        return current;
    }

    private AutomationElement Wait(Func<AutomationElement?> find, CancellationToken token) =>
        ui.Wait(find, token, retryStale: !_passwordWritten);

    private AutomationElement WaitInDialog(Func<AutomationElement, AutomationElement?> find, CancellationToken token) =>
        Wait(() => FindCurrentDialog() is { } window ? find(window) : null, token);

    internal AutomationElement? FindConnectDialog(bool exhaustive = false)
    {
        if (exhaustive)
            return SelectConnectionDialog(ui.ProcessElements(ControlType.Window).ToArray());

        // SSMS exposes its modal dialog either as a desktop child or as an
        // immediate child of its main window. Scope the search to this process
        // and avoid walking the entire Object Explorer on every poll.
        var windows = ui.ProcessElements(ControlType.Window, TreeScope.Element | TreeScope.Children).ToArray();
        var found = SelectConnectionDialog(windows);
        // Retain the library's deeper search for builds with nested dialogs.
        return found ?? SelectConnectionDialog(ui.ProcessElements(ControlType.Window).ToArray());
    }

    private static AutomationElement? SelectConnectionDialog(AutomationElement[] windows)
    {
        if (windows.Any(element => IsLabel(element, "Error", "Advanced Information", "Microsoft SQL Server Management Studio Error")))
            throw new SsmsUiAutomationException("SSMS displayed an error dialog. Inspect it manually.");

        return Unique(windows.Where(element =>
                IsLabel(element, "Connect")
                || element.Current.Name.Contains("Connect to Server", StringComparison.OrdinalIgnoreCase)),
            "SSMS connection dialog");
    }

    private void SetText(string label, string value, CancellationToken token)
    {
        var field = WaitInDialog(window => ui.FindReadyTextField(window, label), token);
        var pattern = WritableValue(field);
        ui.Check(token);
        ui.AssertOwned(field);
        token.ThrowIfCancellationRequested();
        pattern.SetValue(value);
    }

    private bool ReadCheckBox(AutomationElement parent, string label)
    {
        var state = Pattern<TogglePattern>(ui.Required(parent, ControlType.CheckBox, label), TogglePattern.Pattern)
            .Current.ToggleState;
        return state switch
        {
            ToggleState.On => true,
            ToggleState.Off => false,
            _ => throw new SsmsUiAutomationException($"The SSMS {label} setting is indeterminate.")
        };
    }

    private void SetCheckBox(string label, bool value, CancellationToken token)
    {
        _ = WaitInDialog(window => ui.FindControl(window, ControlType.CheckBox, label), token);
        if (ReadCheckBox(CurrentDialog(), label) == value)
            return;

        // An already-correct disabled checkbox is acceptable (e.g. strict
        // encryption); otherwise wait until the control can actually change.
        var field = WaitInDialog(window => ui.FindReadyControl(window, ControlType.CheckBox, label), token);
        ui.Check(token);
        ui.AssertOwned(field);
        if (ReadCheckBox(CurrentDialog(), label) == value)
            return;

        var toggle = Pattern<TogglePattern>(field, TogglePattern.Pattern);
        token.ThrowIfCancellationRequested();
        toggle.Toggle();

        if (ReadCheckBox(CurrentDialog(), label) != value)
            throw new SsmsUiAutomationException($"SSMS did not retain the required {label} setting.");
    }

    private AutomationElement? FindReadyPassword(AutomationElement window)
    {
        var field = Unique(ui.Controls(window, ControlType.Edit).Where(element => element.Current.IsPassword),
            "SSMS password field");
        if (field is null)
            return null;

        ui.AssertOwned(field);
        return !field.Current.IsOffscreen && IsWritable(field) ? field : null;
    }

    private AutomationElement FindPassword(AutomationElement window) =>
        FindReadyPassword(window)
            ?? throw new SsmsUiAutomationException("The SSMS password field is unavailable or not writable.");

    private AutomationElement? FindConnectButton(AutomationElement window, bool requireEnabled)
    {
        var button = Unique(ui.Controls(window, ControlType.Button).Where(element =>
            IsLabel(element, "Connect") || element.Current.AutomationId == "OkButton"), "Connect button");
        if (button is null || button.Current.IsOffscreen
            || !button.TryGetCurrentPattern(InvokePattern.Pattern, out _))
            return null;

        return !requireEnabled || button.Current.IsEnabled ? button : null;
    }

    private bool MatchesEncryption(string name) =>
        target.Encryption switch
        {
            SsmsEncryption.Optional => name.Equals("Optional", StringComparison.OrdinalIgnoreCase),
            SsmsEncryption.Mandatory => name.Equals("Mandatory", StringComparison.OrdinalIgnoreCase),
            SsmsEncryption.Strict => name.Equals("Strict", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Strict (SQL Server 2022 and Azure SQL)", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Strict (Minimum SQL Server 2022 and Azure SQL)", StringComparison.OrdinalIgnoreCase),
            _ => false
        };

    private static bool IsSqlAuthentication(string name) =>
        name.Equals("SQL Server Authentication", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        // Never clear a password after Connect may have been invoked. Before then,
        // clear only the exact previously identified password field in the same dialog.
        if (!_passwordWritten || _connectInvoked || _passwordField is not { } field)
            return;

        try
        {
            var current = FindPassword(CurrentDialog());
            if (Automation.Compare(field, current))
            {
                ui.AssertOwned(current);
                WritableValue(current).SetValue(string.Empty);
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup; the provider or dialog may already be unavailable.
        }
        finally
        {
            _passwordField = null;
        }
    }
}
