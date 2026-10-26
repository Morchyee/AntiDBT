using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace AntiDbt.Desktop;

// WPF UI 4.3.0's item peer exposes DataItem but no activation pattern. Keep its actual
// navigation/keyboard implementation and supply the standard button automation contract.
internal sealed class SettingsNavigationItem : NavigationViewItem
{
    protected override AutomationPeer OnCreateAutomationPeer() => new NavigationItemPeer(this);

    sealed class NavigationItemPeer(SettingsNavigationItem item) : FrameworkElementAutomationPeer(item), IInvokeProvider
    {
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        protected override string GetClassNameCore() => nameof(SettingsNavigationItem);
        protected override string GetNameCore() => AutomationProperties.GetName(item);
        public void Invoke()
        {
            if (!item.IsEnabled) throw new ElementNotEnabledException();
            if (!item.IsLoaded) throw new ElementNotAvailableException();
            item.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(item.OnClick));
        }
    }
}
