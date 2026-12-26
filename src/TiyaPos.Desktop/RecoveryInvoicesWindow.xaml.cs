using System.Windows;
using System.Windows.Controls;
using TiyaPos.Services;

namespace TiyaPos;

public partial class RecoveryInvoicesWindow : Window
{
    private readonly RecoveryAuditService _service;

    public RecoveryInvoicesWindow(PosDatabase database)
    {
        InitializeComponent();
        _service = new RecoveryAuditService(database);
        RefreshData();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshData();
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshData();

    private void RefreshData()
    {
        try { RecoveredGrid.ItemsSource = _service.Search(SearchBox?.Text); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "سوابق بازیابی", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}
