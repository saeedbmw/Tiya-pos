using System.Globalization;
using System.Windows;

namespace TiyaPos;

public partial class AmountEntryWindow : Window
{
    public long AmountToman { get; private set; }
    public AmountEntryWindow(string prompt)
    {
        InitializeComponent(); PromptText.Text = prompt; AmountBox.Focus();
    }
    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var raw = new string(AmountBox.Text.Where(char.IsDigit).ToArray());
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        { MessageBox.Show("مبلغ معتبر و بیشتر از صفر وارد کنید."); return; }
        AmountToman = amount; DialogResult = true;
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
