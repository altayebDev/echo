using System;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;
using Avalonia.LogicalTree;
using Echo.Core.ViewModels;

namespace Echo.Views;

public partial class AudiogramPage : UserControl
{
    public AudiogramPage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => HookViewModel();
        AttachedToLogicalTree += (_, _) => HookViewModel();
    }

    /// <summary>The popup is triggered from the view model's EditBlocked event:
    /// the VM owns the rule, the view owns how it is presented.</summary>
    private void HookViewModel()
    {
        if (DataContext is AudiogramViewModel vm)
        {
            vm.EditBlocked -= OnEditBlocked;
            vm.EditBlocked += OnEditBlocked;
        }
    }

    private void OnEditBlocked(object? sender, EventArgs e)
    {
        var host = this.FindControl<Control>("HeaderArea");
        if (host is not null)
        {
            FlyoutBase.ShowAttachedFlyout(host);
        }
    }
}
