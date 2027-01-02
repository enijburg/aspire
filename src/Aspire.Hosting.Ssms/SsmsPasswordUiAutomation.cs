using System.Diagnostics;
using System.Runtime.Versioning;
using System.Windows.Automation;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal static class SsmsPasswordUiAutomation
{
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan _startupTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan _connectionTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _secretTimeout = TimeSpan.FromSeconds(10);

    // All UIA elements and provider calls stay on a dedicated MTA thread.
    public static Task OpenAsync(
        string ssmsPath,
        SsmsConnectionTarget target,
        Func<CancellationToken, Task<string>> getPassword,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(ssmsPath);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(getPassword);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Run(ssmsPath, target, getPassword, cancellationToken);
                completion.TrySetResult();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (SsmsUiAutomationException ex)
            {
                completion.TrySetException(ex);
            }
            catch (Exception)
            {
                completion.TrySetException(new SsmsUiAutomationException(
                    "SSMS automation could not finish. Complete the connection manually in SSMS."));
            }
        })
        {
            IsBackground = true,
            Name = "SSMS UI Automation"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return completion.Task;
    }

    private static void Run(
        string ssmsPath,
        SsmsConnectionTarget target,
        Func<CancellationToken, Task<string>> getPassword,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Local namespace is scoped to the Windows session. Never queue a password.
        using var lease = new Mutex(false, @"Local\Aspire.SsmsUiAutomation");
        var acquired = false;
        try
        {
            try
            {
                acquired = lease.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                throw new SsmsUiAutomationException("Another SSMS automation session is active.");

            var psi = new ProcessStartInfo
            {
                FileName = ssmsPath,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-nosplash");
            // Restrict inherited environment to standard Windows/session variables.
            var inheritedEnvironment = new[]
            {
                "SystemRoot", "windir", "SystemDrive", "ProgramFiles", "ProgramFiles(x86)",
                "ProgramW6432", "ProgramData", "LOCALAPPDATA", "APPDATA", "USERPROFILE",
                "USERNAME", "USERDOMAIN", "HOMEDRIVE", "HOMEPATH", "TEMP", "TMP",
                "COMSPEC", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "OS"
            };
            var environment = inheritedEnvironment
                .Select(name => (Name: name, Value: Environment.GetEnvironmentVariable(name)))
                .Where(entry => entry.Value is not null)
                .ToArray();
            psi.Environment.Clear();
            foreach (var entry in environment)
                psi.Environment[entry.Name] = entry.Value;

            // Provide only the system search path, not developer/apphost-specific PATH entries.
            if (Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
                psi.Environment["PATH"] = $"{Path.Combine(systemRoot, "System32")};{systemRoot}";

            cancellationToken.ThrowIfCancellationRequested();
            using var process = Process.Start(psi)
                ?? throw new SsmsUiAutomationException("Could not start SQL Server Management Studio.");

            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(_startupTimeout);
            using var session = new Session(process, target);
            try
            {
                session.Prepare(startup.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SsmsUiAutomationException("Timed out preparing the SSMS connection. Finish manually in SSMS.");
            }

            try
            {
                using var secretDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                secretDeadline.CancelAfter(_secretTimeout);
                // Recheck the target before asking Aspire for the current secret.
                session.ValidatePreparedDialog(secretDeadline.Token);
                var password = getPassword(secretDeadline.Token).WaitAsync(secretDeadline.Token)
                    .GetAwaiter().GetResult();
                if (string.IsNullOrEmpty(password))
                    throw new SsmsUiAutomationException("The SQL login password is unavailable.");

                try
                {
                    session.Submit(password, secretDeadline.Token);
                }
                finally
                {
                    // Managed strings cannot be reliably erased; drop our reference promptly.
                    password = string.Empty;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SsmsUiAutomationException("SSMS credential submission timed out. Check the connection manually.");
            }

            using var verification = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            verification.CancelAfter(_connectionTimeout);
            try
            {
                session.VerifyConnectionAndOpenQuery(verification.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SsmsUiAutomationException(
                    "Connect was invoked, but the SSMS connection and query database could not be verified. Check SSMS manually.");
            }

            // Do not kill SSMS, including after failure, handoff or cancellation.
        }
        finally
        {
            if (acquired)
                lease.ReleaseMutex();
        }
    }

    private sealed class Session : IDisposable
    {
        private readonly Process _process;
        private readonly SsmsConnectionTarget _target;
        private readonly int _processId;
        private readonly DateTime _startTime;
        private readonly AutomationElement _root;
        private readonly Condition _processCondition;
        private AutomationElement? _dialog;
        private AutomationElement? _passwordField;
        private bool _passwordWritten;
        private bool _connectInvoked;

        public Session(Process process, SsmsConnectionTarget target)
        {
            _process = process;
            _target = target;
            _processId = _process.Id;
            _startTime = _process.StartTime;
            _root = AutomationElement.RootElement
                ?? throw new SsmsUiAutomationException("The Windows UI Automation desktop is unavailable.");
            _processCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, _processId);

            using var current = Process.GetCurrentProcess();
            if (_process.SessionId != current.SessionId)
                throw new SsmsUiAutomationException("SSMS is not in the AppHost's Windows session.");
        }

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
                        ProcessElements(ControlType.Button).Where(element => IsLabel(element, "Connect Object Explorer...")),
                        "Object Explorer connection command");
                    if (button is { Current.IsEnabled: true }
                        && button.TryGetCurrentPattern(InvokePattern.Pattern, out _))
                    {
                        if (!readyClock.IsRunning)
                            readyClock.Start();

                        if (readyClock.Elapsed >= TimeSpan.FromMilliseconds(500))
                        {
                            Check(token);
                            // The built-in startup dialog can appear while polling
                            // the Object Explorer command. Prefer it if it exists.
                            if (FindConnectDialog() is { } startupDialog)
                                return startupDialog;
                            Invoke(button, token);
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
                FindReadyCombo(window, "Authentication", IsSqlAuthentication), token);
            SelectOption(authentication, IsSqlAuthentication, token);

            SetText("Server Name", _target.ServerName, token);
            SetText("User Name", _target.Login, token);
            SetText("Database Name", _target.DatabaseName, token);
            var encryption = WaitInDialog(window =>
                FindReadyCombo(window, "Encryption", MatchesEncryption), token);
            SelectOption(encryption, MatchesEncryption, token);
            SetCheckBox("Trust Server Certificate", _target.TrustServerCertificate, token);
            SetCheckBox("Remember Password", false, token);

            // The password provider and Connect button may materialize after the
            // non-secret settings. Do not fetch the secret until both are present.
            _ = WaitInDialog(FindReadyPassword, token);
            _ = WaitInDialog(window => FindConnectButton(window, requireEnabled: false), token);
            ValidatePreparedDialog(token);
        }

        public void ValidatePreparedDialog(CancellationToken token)
        {
            Check(token);
            // Before touching a credential, inspect every window in the
            // launched process so a nested competing dialog cannot be missed.
            var window = CurrentDialog(exhaustive: true);
            if (!_target.MatchesEndpoint(ReadText(window, "Server Name"))
                || !string.Equals(ReadText(window, "User Name"), _target.Login, StringComparison.Ordinal)
                || !string.Equals(ReadText(window, "Database Name"), _target.DatabaseName, StringComparison.Ordinal)
                || !IsSqlAuthentication(ReadSelection(Required(window, ControlType.ComboBox, "Authentication")))
                || !MatchesEncryption(ReadSelection(Required(window, ControlType.ComboBox, "Encryption")))
                || ReadCheckBox(window, "Trust Server Certificate") != _target.TrustServerCertificate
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
            if (ProcessElements(ControlType.TreeItem).Any(MatchesConnectedServer))
                throw new SsmsUiAutomationException("The selected server is already present in the launched SSMS session. Finish manually.");

            var window = CurrentDialog();
            var field = FindPassword(window);
            Check(token);
            AssertOwned(field);
            _passwordField = field;
            // Do not read the password field's value, even for validation.
            // Mark before calling the provider, since an exception need not mean no write occurred.
            var passwordValue = WritableValue(field);
            token.ThrowIfCancellationRequested();
            if (!field.Current.IsPassword || field.Current.IsOffscreen)
                throw new SsmsUiAutomationException("The verified SSMS password field changed before credential entry.");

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

            Check(token);
            _connectInvoked = true;
            Invoke(currentButton, token);
            _passwordField = null;
        }

        public void VerifyConnectionAndOpenQuery(CancellationToken token)
        {
            var connected = Wait(() =>
            {
                if (FindConnectDialog() is not null)
                    return null;
                return Unique(ProcessElements(ControlType.TreeItem).Where(element =>
                        MatchesConnectedServerName(element.Cached.Name)
                        && MatchesConnectedServer(element) && IsInObjectExplorer(element)),
                    "connected Object Explorer server");
            }, token);

            Check(token);
            AssertOwned(connected);
            var selection = Pattern<SelectionItemPattern>(connected, SelectionItemPattern.Pattern);
            selection.Select();
            var mainWindow = FindOwningWindow(connected);

            // Record existing query tabs so an unrelated tab cannot establish success.
            var existingTabs = Controls(mainWindow, ControlType.TabItem).Where(IsQueryTab).ToArray();
            var newQuery = Wait(() => Unique(
                Controls(mainWindow, ControlType.Button).Where(element => IsLabel(element, "New Query")),
                "New Query button"), token);
            Check(token);
            if (!selection.Current.IsSelected || !MatchesConnectedServer(connected))
                throw new SsmsUiAutomationException("The selected Object Explorer server changed before New Query.");

            Invoke(newQuery, token);

            var queryTab = Wait(() => Unique(
                Controls(mainWindow, ControlType.TabItem).Where(element =>
                    IsQueryTab(element)
                    && !existingTabs.Any(previous => Automation.Compare(previous, element))
                    && element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern)
                    && pattern is SelectionItemPattern tabSelection && tabSelection.Current.IsSelected),
                "new selected query tab"), token);

            var database = Wait(() => Unique(
                Controls(mainWindow, ControlType.ComboBox).Where(element =>
                    IsLabel(element, "Database", "Available Databases", "Database Name")),
                "query editor database selector"), token);

            if (!Pattern<SelectionItemPattern>(queryTab, SelectionItemPattern.Pattern).Current.IsSelected)
                throw new SsmsUiAutomationException("The active query tab changed. Check SSMS manually.");

            if (!string.Equals(ReadSelection(database), _target.DatabaseName, StringComparison.Ordinal))
            {
                SelectOption(database, name => string.Equals(name, _target.DatabaseName, StringComparison.Ordinal), token);
            }

            Check(token);
            if (!Pattern<SelectionItemPattern>(queryTab, SelectionItemPattern.Pattern).Current.IsSelected
                || !string.Equals(ReadSelection(database), _target.DatabaseName, StringComparison.Ordinal)
                || !MatchesConnectedServer(connected))
                throw new SsmsUiAutomationException("The SSMS query database could not be verified. Check the editor manually.");
        }

        private bool IsInObjectExplorer(AutomationElement element)
        {
            for (var parent = TreeWalker.ControlViewWalker.GetParent(element);
                 parent is not null && parent.Current.ProcessId == _processId;
                 parent = TreeWalker.ControlViewWalker.GetParent(parent))
            {
                if (IsLabel(parent, "Object Explorer"))
                    return true;
            }

            return false;
        }

        private AutomationElement FindOwningWindow(AutomationElement element)
        {
            AutomationElement? window = null;
            for (var parent = TreeWalker.ControlViewWalker.GetParent(element);
                 parent is not null && parent.Current.ProcessId == _processId;
                 parent = TreeWalker.ControlViewWalker.GetParent(parent))
            {
                if (parent.Current.ControlType == ControlType.Window)
                    window = parent;
            }

            return window ?? throw new SsmsUiAutomationException("The Object Explorer window could not be established.");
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
            AssertOwned(current);
            return current;
        }

        private AutomationElement WaitInDialog(Func<AutomationElement, AutomationElement?> find, CancellationToken token) =>
            Wait(() => FindCurrentDialog() is { } window ? find(window) : null, token);

        private AutomationElement? FindConnectDialog(bool exhaustive = false)
        {
            if (exhaustive)
                return SelectConnectionDialog(ProcessElements(ControlType.Window).ToArray());

            // SSMS exposes its modal dialog either as a desktop child or as an
            // immediate child of its main window. Scope the search to this process
            // and avoid walking the entire Object Explorer on every poll.
            var windows = ProcessElements(ControlType.Window, TreeScope.Element | TreeScope.Children).ToArray();
            var found = SelectConnectionDialog(windows);
            // Retain the library's deeper search for builds with nested dialogs.
            return found ?? SelectConnectionDialog(ProcessElements(ControlType.Window).ToArray());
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

        private IEnumerable<AutomationElement> ProcessElements(
            ControlType controlType, TreeScope scope = TreeScope.Element | TreeScope.Descendants)
        {
            foreach (AutomationElement window in _root.FindAll(TreeScope.Children, _processCondition))
            {
                foreach (var element in FindVisibleControls(window, controlType, scope))
                    yield return element;
            }
        }

        private IEnumerable<AutomationElement> Controls(AutomationElement parent, ControlType controlType)
        {
            AssertOwned(parent);
            return FindVisibleControls(parent, controlType, TreeScope.Descendants);
        }

        private IEnumerable<AutomationElement> FindVisibleControls(
            AutomationElement parent, ControlType controlType, TreeScope scope)
        {
            // Cache visibility and names during discovery, during UI Automation scans;
            // security-critical ownership and settings are always read live again.
            var cache = new CacheRequest();
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElement.NameProperty);
            AutomationElementCollection elements;
            using (cache.Activate())
            {
                elements = parent.FindAll(scope,
                    new AndCondition(_processCondition,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, controlType)));
            }

            foreach (AutomationElement element in elements)
            {
                if (!element.Cached.IsOffscreen)
                    yield return element;
            }
        }

        private AutomationElement? FindControl(AutomationElement parent, ControlType type, string label) =>
            Unique(Controls(parent, type).Where(element => IsLabel(element, label)), label);

        private AutomationElement? FindReadyControl(AutomationElement parent, ControlType type, string label) =>
            FindControl(parent, type, label) is { Current.IsEnabled: true } field ? field : null;

        private AutomationElement? FindReadyCombo(
            AutomationElement parent, string label, Func<string, bool> matches)
        {
            var combo = FindControl(parent, ControlType.ComboBox, label);
            if (combo is null)
                return null;

            // A disabled, already-correct selection is acceptable. A blank
            // selection may also be configurable.
            if (TryReadSelection(combo) is { } selected && matches(selected))
                return combo;

            return combo.Current.IsEnabled
                && combo.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _)
                ? combo : null;
        }

        private AutomationElement Required(AutomationElement parent, ControlType type, string label) =>
            FindControl(parent, type, label)
            ?? throw new SsmsUiAutomationException($"The SSMS {label} control is unavailable. Finish manually.");

        private AutomationElement? FindTextField(AutomationElement parent, string label)
        {
            // SSMS exposes labelled Edit controls; some builds also
            // expose an editable ComboBox and its child Edit.
            var edit = FindControl(parent, ControlType.Edit, label);
            if (edit is not null && (edit.Current.IsPassword || IsWritable(edit)))
                return edit;

            var combo = FindControl(parent, ControlType.ComboBox, label);
            if (combo is null)
                return edit;

            if (combo.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                && pattern is ValuePattern value && !value.Current.IsReadOnly)
                return combo;

            return Unique(Controls(combo, ControlType.Edit), label) ?? edit;
        }

        private AutomationElement? FindReadyTextField(AutomationElement parent, string label)
        {
            var field = FindTextField(parent, label);
            if (field is null)
                return null;

            if (field.Current.IsPassword)
                throw new SsmsUiAutomationException("A non-secret SSMS field unexpectedly identifies a password control.");

            return IsWritable(field) ? field : null;
        }

        private void SetText(string label, string value, CancellationToken token)
        {
            var field = WaitInDialog(window => FindReadyTextField(window, label), token);
            var pattern = WritableValue(field);
            Check(token);
            AssertOwned(field);
            pattern.SetValue(value);
        }

        private string ReadText(AutomationElement parent, string label)
        {
            var field = FindTextField(parent, label)
                ?? throw new SsmsUiAutomationException($"The SSMS {label} field is unavailable.");
            if (field.Current.IsPassword)
                throw new SsmsUiAutomationException("A non-secret SSMS field unexpectedly identifies a password control.");

            return Pattern<ValuePattern>(field, ValuePattern.Pattern).Current.Value;
        }

        private static string ReadSelection(AutomationElement combo) =>
            TryReadSelection(combo)
                ?? throw new SsmsUiAutomationException("An SSMS selection could not be read back.");

        private static string? TryReadSelection(AutomationElement combo)
        {
            if (combo.Current.IsPassword)
                throw new SsmsUiAutomationException("An SSMS dropdown unexpectedly identifies a password control.");

            if (combo.TryGetCurrentPattern(SelectionPattern.Pattern, out var pattern)
                && pattern is SelectionPattern selection)
            {
                var selected = selection.Current.GetSelection();
                if (selected.Length == 1 && !string.IsNullOrEmpty(selected[0].Current.Name))
                    return selected[0].Current.Name;
            }

            if (combo.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern)
                && valuePattern is ValuePattern value)
                return value.Current.Value;

            return null;
        }

        private void SelectOption(AutomationElement combo, Func<string, bool> matches, CancellationToken token)
        {
            if (TryReadSelection(combo) is { } current && matches(current))
                return;

            Check(token);
            AssertOwned(combo);
            var expand = Pattern<ExpandCollapsePattern>(combo, ExpandCollapsePattern.Pattern);
            expand.Expand();
            var option = Wait(() =>
            {
                AssertOwned(combo);
                if (expand.Current.ExpandCollapseState != ExpandCollapseState.Expanded)
                    return null;

                var direct = Unique(Controls(combo, ControlType.ListItem)
                    .Where(element => matches(element.Current.Name)), "dropdown option");
                // WPF can host the open dropdown in a separate popup window.
                // Find these options within the launched process.
                // Restrict the fallback to a unique, visible, enabled list item;
                // selecting an option must change the original combo's selection.
                var candidate = direct ?? Unique(ProcessElements(ControlType.ListItem)
                    .Where(element => matches(element.Current.Name)), "dropdown popup option");
                return candidate is { Current.IsEnabled: true } ? candidate : null;
            }, token);

            Check(token);
            AssertOwned(combo);
            AssertOwned(option);
            if (expand.Current.ExpandCollapseState != ExpandCollapseState.Expanded)
                throw new SsmsUiAutomationException("The SSMS dropdown closed before selection.");
            Pattern<SelectionItemPattern>(option, SelectionItemPattern.Pattern).Select();
            // The provider may update the selection asynchronously. Verify the
            // original control, not the popup, before continuing.
            _ = Wait(() => TryReadSelection(combo) is { } selected && matches(selected) ? combo : null, token);
        }

        private bool ReadCheckBox(AutomationElement parent, string label)
        {
            var state = Pattern<TogglePattern>(Required(parent, ControlType.CheckBox, label), TogglePattern.Pattern)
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
            _ = WaitInDialog(window => FindControl(window, ControlType.CheckBox, label), token);
            if (ReadCheckBox(CurrentDialog(), label) == value)
                return;

            // An already-correct disabled checkbox is acceptable (e.g. strict
            // encryption); otherwise wait until the control can actually change.
            var field = WaitInDialog(window => FindReadyControl(window, ControlType.CheckBox, label), token);
            Check(token);
            AssertOwned(field);
            if (ReadCheckBox(CurrentDialog(), label) == value)
                return;

            Pattern<TogglePattern>(field, TogglePattern.Pattern).Toggle();

            if (ReadCheckBox(CurrentDialog(), label) != value)
                throw new SsmsUiAutomationException($"SSMS did not retain the required {label} setting.");
        }

        private AutomationElement? FindReadyPassword(AutomationElement window)
        {
            var field = Unique(Controls(window, ControlType.Edit).Where(element => element.Current.IsPassword),
                "SSMS password field");
            if (field is null)
                return null;

            AssertOwned(field);
            return !field.Current.IsOffscreen && IsWritable(field) ? field : null;
        }

        private AutomationElement FindPassword(AutomationElement window) =>
            FindReadyPassword(window)
                ?? throw new SsmsUiAutomationException("The SSMS password field is unavailable or not writable.");

        private AutomationElement? FindConnectButton(AutomationElement window, bool requireEnabled)
        {
            var button = Unique(Controls(window, ControlType.Button).Where(element =>
                IsLabel(element, "Connect") || element.Current.AutomationId == "OkButton"), "Connect button");
            if (button is null || button.Current.IsOffscreen
                || !button.TryGetCurrentPattern(InvokePattern.Pattern, out _))
                return null;

            return !requireEnabled || button.Current.IsEnabled ? button : null;
        }

        private bool MatchesConnectedServer(AutomationElement element) =>
            MatchesConnectedServerName(element.Current.Name);

        private bool MatchesConnectedServerName(string name) =>
            _target.MatchesObjectExplorerIdentity(name);

        private bool MatchesEncryption(string name) =>
            _target.Encryption switch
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

        private static bool IsQueryTab(AutomationElement element) =>
            element.Current.Name.StartsWith("SQLQuery", StringComparison.OrdinalIgnoreCase)
            && element.Current.Name.Contains(".sql", StringComparison.OrdinalIgnoreCase);

        private static bool IsLabel(AutomationElement element, params string[] labels)
        {
            var name = element.Current.Name.Replace("&", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal).Trim(' ', ':');
            return labels.Any(label => name.Equals(label, StringComparison.OrdinalIgnoreCase));
        }

        private static AutomationElement? Unique(IEnumerable<AutomationElement> elements, string description)
        {
            AutomationElement? result = null;
            foreach (var element in elements)
            {
                if (result is not null && !Automation.Compare(result, element))
                    throw new SsmsUiAutomationException($"Multiple matches for the {description} were found. Finish manually.");

                result = element;
            }

            return result;
        }

        private static T Pattern<T>(AutomationElement element, AutomationPattern pattern) where T : BasePattern
        {
            if (!element.TryGetCurrentPattern(pattern, out var value) || value is not T typed)
                throw new SsmsUiAutomationException("A required SSMS UI Automation pattern is unavailable. Finish manually.");

            return typed;
        }

        private static bool IsWritable(AutomationElement field) =>
            field.Current.IsEnabled
            && field.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
            && pattern is ValuePattern value && !value.Current.IsReadOnly;

        private static ValuePattern WritableValue(AutomationElement field)
        {
            var value = Pattern<ValuePattern>(field, ValuePattern.Pattern);
            if (!field.Current.IsEnabled || value.Current.IsReadOnly)
                throw new SsmsUiAutomationException("A required SSMS field is not writable. Finish manually.");

            return value;
        }

        private void Invoke(AutomationElement element, CancellationToken token)
        {
            AssertOwned(element);
            if (!element.Current.IsEnabled)
                throw new SsmsUiAutomationException("A required SSMS command is disabled.");

            var invoke = Pattern<InvokePattern>(element, InvokePattern.Pattern);
            token.ThrowIfCancellationRequested();
            invoke.Invoke();
        }

        private void AssertOwned(AutomationElement element)
        {
            if (_process.HasExited || _process.StartTime != _startTime || element.Current.ProcessId != _processId)
                throw new SsmsUiAutomationException("SSMS process ownership could not be verified. Finish manually.");
        }

        private void Check(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_process.HasExited || _process.StartTime != _startTime)
                throw new SsmsUiAutomationException("The launched SSMS process exited or changed. Finish manually.");
        }

        private AutomationElement Wait(Func<AutomationElement?> find, CancellationToken token)
        {
            while (true)
            {
                Check(token);
                try
                {
                    if (find() is { } element)
                    {
                        Check(token);
                        AssertOwned(element);
                        return element;
                    }
                }
                catch (ElementNotAvailableException) when (!_passwordWritten)
                {
                    // Only before credential entry can transient stale UI be retried.
                }

                if (token.WaitHandle.WaitOne(_pollInterval))
                    token.ThrowIfCancellationRequested();
            }
        }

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
                    AssertOwned(current);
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
}
