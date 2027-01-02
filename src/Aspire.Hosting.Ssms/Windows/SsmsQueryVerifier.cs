using System.Runtime.Versioning;
using System.Windows.Automation;
using static Aspire.Hosting.Ssms.WindowsUiAutomation;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal sealed class SsmsQueryVerifier(WindowsUiAutomation ui, SsmsConnectionDialog dialog, SsmsConnectionTarget target)
{
    public void VerifyConnectionAndOpenQuery(CancellationToken token)
    {
        var connected = ui.Wait(() =>
        {
            if (dialog.FindConnectDialog(exhaustive: true) is not null)
                return null;
            return Unique(ui.ProcessElements(ControlType.TreeItem).Where(element =>
                    MatchesConnectedServerName(element.Cached.Name)
                    && MatchesConnectedServer(element) && IsInObjectExplorer(element)),
                "connected Object Explorer server");
        }, token);

        ui.Check(token);
        ui.AssertOwned(connected);
        var selection = Pattern<SelectionItemPattern>(connected, SelectionItemPattern.Pattern);
        token.ThrowIfCancellationRequested();
        selection.Select();
        var mainWindow = FindOwningWindow(connected);

        // Record existing query tabs so an unrelated tab cannot establish success.
        var existingTabs = ui.Controls(mainWindow, ControlType.TabItem).Where(IsQueryTab).ToArray();
        var newQuery = ui.Wait(() => Unique(
            ui.Controls(mainWindow, ControlType.Button).Where(element => IsLabel(element, "New Query")),
            "New Query button"), token);
        ui.Check(token);
        if (!selection.Current.IsSelected || !MatchesConnectedServer(connected))
            throw new SsmsUiAutomationException("The selected Object Explorer server changed before New Query.");

        ui.Invoke(newQuery, token);

        var queryTab = ui.Wait(() => Unique(
            ui.Controls(mainWindow, ControlType.TabItem).Where(element =>
                IsQueryTab(element)
                && !existingTabs.Any(previous => Automation.Compare(previous, element))
                && element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern)
                && pattern is SelectionItemPattern tabSelection && tabSelection.Current.IsSelected),
            "new selected query tab"), token);

        // A selected tab is not enough: read the editor's own complete connection
        // caption. Abort before changing the database if this is another server/login.
        SsmsQueryIdentity? initial = null;
        _ = ui.Wait(() =>
        {
            RequireSelected(queryTab);
            initial = SsmsQueryIdentity.Read(queryTab.Current.Name, target);
            return initial is null ? null : queryTab;
        }, token);
        var original = initial ?? throw new SsmsUiAutomationException("The selected query connection identity is unavailable.");

        var database = ui.Wait(() => Unique(
            ui.Controls(mainWindow, ControlType.ComboBox).Where(element =>
                IsLabel(element, "Database", "Available Databases", "Database Name")),
            "query editor database selector"), token);

        void RequireSameQuery()
        {
            RequireSelected(queryTab);
            if (SsmsQueryIdentity.Read(queryTab.Current.Name, target) is not { } identity
                || identity.SessionId != original.SessionId)
                throw new SsmsUiAutomationException("The selected query connection changed. Check SSMS manually.");
        }

        RequireSameQuery();
        if (!string.Equals(ReadSelection(database), target.DatabaseName, StringComparison.Ordinal))
        {
            ui.SelectOption(database, name => string.Equals(name, target.DatabaseName, StringComparison.Ordinal),
                token, beforeMutation: RequireSameQuery);
        }

        // Wait for the selected editor caption itself to reflect the requested database.
        // Object Explorer and the toolbar alone cannot establish this connection identity.
        _ = ui.Wait(() =>
        {
            RequireSameQuery();
            var identity = SsmsQueryIdentity.Read(queryTab.Current.Name, target);
            if (identity is null || identity.SessionId != original.SessionId
                || !string.Equals(identity.DatabaseName, target.DatabaseName, StringComparison.Ordinal)
                || !string.Equals(ReadSelection(database), target.DatabaseName, StringComparison.Ordinal)
                || !MatchesConnectedServer(connected))
                return null;

            RequireSameQuery();
            return SsmsQueryIdentity.Read(queryTab.Current.Name, target) == identity ? queryTab : null;
        }, token);
    }

    private static void RequireSelected(AutomationElement queryTab)
    {
        if (!Pattern<SelectionItemPattern>(queryTab, SelectionItemPattern.Pattern).Current.IsSelected)
            throw new SsmsUiAutomationException("The active query tab changed. Check SSMS manually.");
    }

    private bool IsInObjectExplorer(AutomationElement element)
    {
        for (var parent = TreeWalker.ControlViewWalker.GetParent(element);
             parent is not null && parent.Current.ProcessId == ui.ProcessId;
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
             parent is not null && parent.Current.ProcessId == ui.ProcessId;
             parent = TreeWalker.ControlViewWalker.GetParent(parent))
        {
            if (parent.Current.ControlType == ControlType.Window)
                window = parent;
        }

        return window ?? throw new SsmsUiAutomationException("The Object Explorer window could not be established.");
    }

    private bool MatchesConnectedServer(AutomationElement element) =>
        MatchesConnectedServerName(element.Current.Name);

    private bool MatchesConnectedServerName(string name) =>
        target.MatchesObjectExplorerIdentity(name);
    private static bool IsQueryTab(AutomationElement element) =>
        element.Current.Name.StartsWith("SQLQuery", StringComparison.OrdinalIgnoreCase)
        && element.Current.Name.Contains(".sql", StringComparison.OrdinalIgnoreCase);
}
