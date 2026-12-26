using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using SentinelDriver.App.ViewModels;

namespace SentinelDriver.App.Views;

public partial class ConsoleView : UserControl
{
    public ConsoleView()
    {
        InitializeComponent();
        Loaded += ConsoleView_Loaded;
        Unloaded += ConsoleView_Unloaded;
    }

    private void ConsoleView_Loaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.FilteredConsoleLogs.CollectionChanged += Logs_CollectionChanged;
    }

    private void ConsoleView_Unloaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.FilteredConsoleLogs.CollectionChanged -= Logs_CollectionChanged;
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.ConsoleAutoScroll && ConsoleListBox.Items.Count > 0)
            ConsoleListBox.ScrollIntoView(ConsoleListBox.Items[^1]);
    }
}
