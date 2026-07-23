using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace WSR.Windows;

/// <summary>
/// Visual-only content that must not create redundant or extremely large UI Automation subtrees.
/// The containing control supplies the meaningful accessible name and interaction pattern.
/// </summary>
internal sealed class DecorativeTextBlock : TextBlock
{
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

internal sealed class DecorativeItemsControl : ItemsControl
{
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

/// <summary>
/// Gives a visual Border a real group peer so its label and active descendants
/// remain discoverable in the UI Automation control and content views.
/// </summary>
internal sealed class AccessibleGroupBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new AccessibleGroupBorderAutomationPeer(this);
}

internal sealed class AccessibleGroupBorderAutomationPeer(AccessibleGroupBorder owner)
    : FrameworkElementAutomationPeer(owner)
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

    protected override string GetClassNameCore() => nameof(AccessibleGroupBorder);

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;
}
