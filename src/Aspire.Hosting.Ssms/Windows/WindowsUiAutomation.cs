using System.Diagnostics;
using System.Runtime.Versioning;
using System.Windows.Automation;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal sealed class WindowsUiAutomation
{
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(150);
    private readonly Process _process;
    private readonly int _processId;
    private readonly DateTime _startTime;
    private readonly AutomationElement _root;
    private readonly Condition _processCondition;

    internal WindowsUiAutomation(Process process)
    {
        _process = process;
        _processId = _process.Id;
        _startTime = _process.StartTime;
        _root = AutomationElement.RootElement
            ?? throw new SsmsUiAutomationException("The Windows UI Automation desktop is unavailable.");
        _processCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, _processId);

        using var current = Process.GetCurrentProcess();
        if (_process.SessionId != current.SessionId)
            throw new SsmsUiAutomationException("SSMS is not in the AppHost's Windows session.");
    }

    internal int ProcessId => _processId;

    internal IEnumerable<AutomationElement> ProcessElements(
        ControlType controlType, TreeScope scope = TreeScope.Element | TreeScope.Descendants)
    {
        foreach (AutomationElement window in _root.FindAll(TreeScope.Children, _processCondition))
        {
            foreach (var element in FindVisibleControls(window, controlType, scope))
                yield return element;
        }
    }

    internal IEnumerable<AutomationElement> Controls(AutomationElement parent, ControlType controlType)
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

    internal AutomationElement? FindControl(AutomationElement parent, ControlType type, string label) =>
        Unique(Controls(parent, type).Where(element => IsLabel(element, label)), label);

    internal AutomationElement? FindReadyControl(AutomationElement parent, ControlType type, string label) =>
        FindControl(parent, type, label) is { Current.IsEnabled: true } field ? field : null;

    internal AutomationElement? FindReadyCombo(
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

    internal AutomationElement Required(AutomationElement parent, ControlType type, string label) =>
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

    internal AutomationElement? FindReadyTextField(AutomationElement parent, string label)
    {
        var field = FindTextField(parent, label);
        if (field is null)
            return null;

        if (field.Current.IsPassword)
            throw new SsmsUiAutomationException("A non-secret SSMS field unexpectedly identifies a password control.");

        return IsWritable(field) ? field : null;
    }

    internal string ReadText(AutomationElement parent, string label)
    {
        var field = FindTextField(parent, label)
            ?? throw new SsmsUiAutomationException($"The SSMS {label} field is unavailable.");
        if (field.Current.IsPassword)
            throw new SsmsUiAutomationException("A non-secret SSMS field unexpectedly identifies a password control.");

        return Pattern<ValuePattern>(field, ValuePattern.Pattern).Current.Value;
    }

    internal static string ReadSelection(AutomationElement combo) =>
        TryReadSelection(combo)
            ?? throw new SsmsUiAutomationException("An SSMS selection could not be read back.");

    internal static string? TryReadSelection(AutomationElement combo)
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

    internal void SelectOption(AutomationElement combo, Func<string, bool> matches, CancellationToken token, bool retryStale = false, Action? beforeMutation = null)
    {
        if (TryReadSelection(combo) is { } current && matches(current))
            return;

        Check(token);
        AssertOwned(combo);
        var expand = Pattern<ExpandCollapsePattern>(combo, ExpandCollapsePattern.Pattern);
        beforeMutation?.Invoke();
        token.ThrowIfCancellationRequested();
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
        }, token, retryStale);

        Check(token);
        AssertOwned(combo);
        AssertOwned(option);
        if (expand.Current.ExpandCollapseState != ExpandCollapseState.Expanded)
            throw new SsmsUiAutomationException("The SSMS dropdown closed before selection.");
        var selection = Pattern<SelectionItemPattern>(option, SelectionItemPattern.Pattern);
        beforeMutation?.Invoke();
        token.ThrowIfCancellationRequested();
        selection.Select();
        // The provider may update the selection asynchronously. Verify the
        // original control, not the popup, before continuing.
        _ = Wait(() => TryReadSelection(combo) is { } selected && matches(selected) ? combo : null, token, retryStale);
    }

    internal static bool IsLabel(AutomationElement element, params string[] labels)
    {
        var name = element.Current.Name.Replace("&", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal).Trim(' ', ':');
        return labels.Any(label => name.Equals(label, StringComparison.OrdinalIgnoreCase));
    }

    internal static AutomationElement? Unique(IEnumerable<AutomationElement> elements, string description)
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

    internal static T Pattern<T>(AutomationElement element, AutomationPattern pattern) where T : BasePattern
    {
        if (!element.TryGetCurrentPattern(pattern, out var value) || value is not T typed)
            throw new SsmsUiAutomationException("A required SSMS UI Automation pattern is unavailable. Finish manually.");

        return typed;
    }

    internal static bool IsWritable(AutomationElement field) =>
        field.Current.IsEnabled
        && field.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
        && pattern is ValuePattern value && !value.Current.IsReadOnly;

    internal static ValuePattern WritableValue(AutomationElement field)
    {
        var value = Pattern<ValuePattern>(field, ValuePattern.Pattern);
        if (!field.Current.IsEnabled || value.Current.IsReadOnly)
            throw new SsmsUiAutomationException("A required SSMS field is not writable. Finish manually.");

        return value;
    }

    internal void Invoke(AutomationElement element, CancellationToken token, Action? beforeInvoke = null)
    {
        AssertOwned(element);
        if (!element.Current.IsEnabled)
            throw new SsmsUiAutomationException("A required SSMS command is disabled.");

        var invoke = Pattern<InvokePattern>(element, InvokePattern.Pattern);
        token.ThrowIfCancellationRequested();
        beforeInvoke?.Invoke();
        invoke.Invoke();
    }

    internal void AssertOwned(AutomationElement element)
    {
        if (_process.HasExited || _process.StartTime != _startTime || element.Current.ProcessId != _processId)
            throw new SsmsUiAutomationException("SSMS process ownership could not be verified. Finish manually.");
    }

    internal void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_process.HasExited || _process.StartTime != _startTime)
            throw new SsmsUiAutomationException("The launched SSMS process exited or changed. Finish manually.");
    }

    internal AutomationElement Wait(Func<AutomationElement?> find, CancellationToken token, bool retryStale = false)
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
            catch (ElementNotAvailableException) when (retryStale)
            {
                // Only before credential entry can transient stale UI be retried.
            }

            if (token.WaitHandle.WaitOne(_pollInterval))
                token.ThrowIfCancellationRequested();
        }
    }
}
