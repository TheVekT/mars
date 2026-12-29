using Avalonia;
using Avalonia.Controls;

namespace Mars.UI.Views;

public partial class ConnectionPage : UserControl
{
    private ViewModels.ConnectionViewModel? _dialogOwner;

    public ConnectionPage()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateDialogOwner();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearDialogOwner();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (TopLevel.GetTopLevel(this) != null) UpdateDialogOwner();
    }

    private void UpdateDialogOwner()
    {
        ClearDialogOwner();
        if (DataContext is not ViewModels.ConnectionViewModel vm) return;
        _dialogOwner = vm;

        vm.ShowPasswordDialogAsync = async (message) =>
        {
            var window = new Windows.PasswordDialog(message);
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is Window mainWindow)
            {
                return await window.ShowDialog<string?>(mainWindow);
            }
            return null;
        };

        vm.ShowMessageDialogAsync = async (title, message) =>
        {
            var window = new Windows.MessageDialog(title, message);
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is Window mainWindow)
            {
                await window.ShowDialog(mainWindow);
            }
        };

        vm.OpenRemoteControlWindowAsync = async () =>
        {
            var window = new Windows.RemoteControlWindow { DataContext = vm };
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is Window mainWindow)
            {
                await window.ShowDialog(mainWindow);
            }
            else
            {
                window.Show();
            }
        };

        vm.OpenFileExplorerWindowAsync = async () =>
        {
            var window = new Windows.FileExplorerWindow { DataContext = vm };
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is Window mainWindow)
            {
                await window.ShowDialog(mainWindow);
            }
            else
            {
                window.Show();
            }
        };
    }

    private void ClearDialogOwner()
    {
        if (_dialogOwner is not { } vm) return;
        _dialogOwner = null;
        vm.ShowPasswordDialogAsync = null;
        vm.ShowMessageDialogAsync = null;
        vm.OpenRemoteControlWindowAsync = null;
        vm.OpenFileExplorerWindowAsync = null;
    }
}
