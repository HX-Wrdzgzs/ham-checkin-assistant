using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.Core;

namespace HamCheckin.Native.App.Views;

public partial class SessionPickerWindow : Window
{
    public SessionInfo? SelectedSession => SessionList.SelectedItem as SessionInfo;
    public long? DeleteRequestedSessionId { get; private set; }

    public SessionPickerWindow(IReadOnlyList<SessionInfo> sessions)
    {
        InitializeComponent();
        WindowPlacement.Attach(this);
        SourceInitialized += (_, _) => WindowsBackdrop.Apply(this);
        SessionList.ItemsSource = sessions;
        EmptySessionsBanner.Visibility = sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (sessions.Count > 0)
        {
            SessionList.SelectedIndex = 0;
        }
        PreviewKeyDown += Window_PreviewKeyDown;
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSession is null)
        {
            MessageBox.Show("请先选择一个场次。", "选择场次", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }

    private void SessionList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedSession is not null)
        {
            DialogResult = true;
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSession is null)
        {
            MessageBox.Show("请先选择一个场次。", "删除场次", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DeleteRequestedSessionId = SelectedSession.Id;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && SelectedSession is not null)
        {
            DialogResult = true;
            e.Handled = true;
        }
    }
}
