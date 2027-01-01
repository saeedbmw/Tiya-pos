using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using TiyaPos.Services;

namespace TiyaPos;

public partial class InvoiceManagementWindow : Window
{
    private readonly InvoiceManagementService _invoices;
    private readonly ReceiptPrintingService _receipts;
    private readonly SalesService _sales;
    private bool _ready;
    private DateTime? _fromDate;
    private DateTime? _toDate;
    private static readonly PersianCalendar PersianCalendar = new();
    public ObservableCollection<InvoiceListItem> InvoiceRows { get; } = [];

    public InvoiceManagementWindow(Services.PosDatabase database, UserSession actor)
    {
        if (actor is null || !actor.IsManager)
            throw new UnauthorizedAccessException("دسترسی به مرکز مدیریت فاکتورها فقط برای مدیر مجاز است.");
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        // Convert monitor pixels to WPF device-independent units before sizing.
        WindowLayoutService.ApplyFixed(
            this,
            workArea.Width * 0.92 / dpi.DpiScaleX,
            workArea.Height * 0.92 / dpi.DpiScaleY);
        _invoices = new InvoiceManagementService(database);
        _receipts = new ReceiptPrintingService(database);
        _sales = new SalesService(database);
        DataContext = this;
        InvoiceGrid.ItemsSource = InvoiceRows;
        _ready = true;
        RefreshInvoices();
    }

    private void RefreshInvoices()
    {
        if (!_ready) return;
        var status = (StatusFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        var rows = _invoices.Search(SearchBox.Text, status, _fromDate, _toDate);
        InvoiceRows.Clear();
        foreach (var row in rows) InvoiceRows.Add(row);
        CountText.Text = $"{PersianInvoiceFormat.Number(rows.Count)} فاکتور";
        if (rows.Count == 0) ClearDetails();
        else if (InvoiceGrid.SelectedItem is InvoiceListItem selected)
            LoadDetails(selected);
        else InvoiceGrid.SelectedIndex = 0;
    }

    private void ClearDetails()
    {
        InvoiceGrid.SelectedItem = null;
        DetailHeader.Text = "برای مشاهده جزئیات، یک فاکتور را انتخاب کنید";
        DetailMeta.Text = DetailTotals.Text = DetailPayments.Text = CancellationInfo.Text = string.Empty;
        ItemsGrid.ItemsSource = null;
        PrintButton.IsEnabled = CancelButton.IsEnabled = false;
        ViewInvoiceButton.Visibility = Visibility.Collapsed;
        ViewInvoiceButton.IsEnabled = false;
    }

    private void LoadDetails(InvoiceListItem invoice)
    {
        try
        {
            var receipt = _receipts.LoadReceipt(invoice.InvoiceNumber);
            DetailHeader.Text = $"فاکتور شماره {invoice.InvoiceNumberDisplay}  |  {(invoice.IsCancelled ? "لغوشده" : "فعال")}";
            DetailMeta.Text = $"ثبت: {invoice.CreatedAtDisplay}   |   ثبت‌کننده: {invoice.CreatedBy}\nمشتری: {invoice.CustomerName ?? "مشتری ثبت‌نشده"}   |   موبایل: {PersianInvoiceFormat.Digits(invoice.CustomerMobile ?? "—")}";
            DetailTotals.Text = $"جمع کالاها: {PersianInvoiceFormat.Number(receipt.SubtotalToman)} تومان     تخفیف: {PersianInvoiceFormat.Number(receipt.DiscountToman)} تومان\nمبلغ نهایی: {PersianInvoiceFormat.Number(receipt.TotalToman)} تومان";
            DetailPayments.Text = "روش‌های پرداخت: " + (receipt.Payments.Count == 0 ? "ثبت نشده" : string.Join("  |  ", receipt.Payments.Select(p => $"{p.Method}: {PersianInvoiceFormat.Number(p.AmountToman)} تومان")));
            ItemsGrid.ItemsSource = receipt.Items;
            CancellationInfo.Text = invoice.IsCancelled
                ? $"لغو در: {PersianInvoiceFormat.Date(invoice.CancelledAt!)}   |   توسط: {invoice.CancelledBy}\nدلیل لغو: {PersianInvoiceFormat.Digits(invoice.CancellationReason ?? string.Empty)}"
                : string.Empty;
            PrintButton.IsEnabled = true;
            CancelButton.IsEnabled = !invoice.IsCancelled;
        }
        catch (Exception ex)
        {
            ClearDetails();
            MessageBox.Show(this, ex.Message, "خطا در خواندن فاکتور", MessageBoxButton.OK, MessageBoxImage.Warning,
                MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
        }
    }

    private static string Money(long amount) => amount.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));
    private void Filters_Changed(object sender, RoutedEventArgs e) => RefreshInvoices();

    private static string PersianDateText(DateTime date)
    {
        var value = $"{PersianCalendar.GetYear(date):0000}/{PersianCalendar.GetMonth(date):00}/{PersianCalendar.GetDayOfMonth(date):00}";
        return PersianNumberConverter.ToPersianDigits(value);
    }

    private void PersianDate_Click(object sender, RoutedEventArgs e)
    {
        bool isFrom = ReferenceEquals(sender, FromDate);
        var selected = isFrom ? _fromDate : _toDate;
        var basis = selected ?? DateTime.Today;
        int year = PersianCalendar.GetYear(basis);
        int month = PersianCalendar.GetMonth(basis);

        var window = new Window
        {
            Title = "انتخاب تاریخ شمسی", Width = 350, Height = 410,
            ResizeMode = ResizeMode.NoResize, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = FlowDirection.LeftToRight,
            Background = System.Windows.Media.Brushes.White,
            FontFamily = FontFamily
        };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var navigation = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        navigation.ColumnDefinitions.Add(new ColumnDefinition());
        navigation.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        navigation.ColumnDefinitions.Add(new ColumnDefinition());
        var previous = new Button { Content = "‹", MinHeight = 32 };
        var next = new Button { Content = "›", MinHeight = 32 };
        var heading = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold, FontSize = 14 };
        Grid.SetColumn(heading, 1); Grid.SetColumn(next, 2);
        navigation.Children.Add(previous); navigation.Children.Add(heading); navigation.Children.Add(next);
        DockPanel.SetDock(navigation, Dock.Top); panel.Children.Add(navigation);
        var days = new UniformGrid { Columns = 7 };
        panel.Children.Add(days);

        void RenderCalendar()
        {
            days.Children.Clear();
            heading.Text = PersianNumberConverter.ToPersianDigits($"{year:0000}/{month:00}");
            foreach (var name in new[] { "ش", "ی", "د", "س", "چ", "پ", "ج" })
                days.Children.Add(new TextBlock { Text = name, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 5, 0, 8) });
            var firstDay = PersianCalendar.ToDateTime(year, month, 1, 0, 0, 0, 0);
            int offset = ((int)firstDay.DayOfWeek + 1) % 7;
            for (int i = 0; i < offset; i++) days.Children.Add(new Border());
            for (int day = 1; day <= PersianCalendar.GetDaysInMonth(year, month); day++)
            {
                int chosenDay = day;
                var button = new Button
                {
                    Content = PersianNumberConverter.ToPersianDigits(day.ToString()),
                    Margin = new Thickness(2), MinHeight = 34,
                    Background = selected?.Date == PersianCalendar.ToDateTime(year, month, day, 0, 0, 0, 0).Date
                        ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(252, 238, 243))
                        : System.Windows.Media.Brushes.White
                };
                button.Click += (_, _) =>
                {
                    var value = PersianCalendar.ToDateTime(year, month, chosenDay, 0, 0, 0, 0);
                    if (isFrom) { _fromDate = value; FromDate.Content = PersianDateText(value); }
                    else { _toDate = value; ToDate.Content = PersianDateText(value); }
                    window.DialogResult = true;
                    RefreshInvoices();
                };
                days.Children.Add(button);
            }
        }

        previous.Click += (_, _) => { if (--month == 0) { month = 12; year--; } RenderCalendar(); };
        next.Click += (_, _) => { if (++month == 13) { month = 1; year++; } RenderCalendar(); };
        window.Content = panel;
        RenderCalendar();
        window.ShowDialog();
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshInvoices();
    private void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        StatusFilter.SelectedIndex = 0;
        _fromDate = null;
        _toDate = null;
        FromDate.Content = ToDate.Content = "انتخاب تاریخ";
        RefreshInvoices();
    }
    private void InvoiceGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InvoiceGrid.SelectedItem is InvoiceListItem invoice)
        {
            ViewInvoiceButton.Visibility = Visibility.Visible;
            ViewInvoiceButton.IsEnabled = true;
            LoadDetails(invoice);
        }
        else
        {
            ViewInvoiceButton.Visibility = Visibility.Collapsed;
            ViewInvoiceButton.IsEnabled = false;
        }
    }


    private void ViewInvoice_Click(object sender, RoutedEventArgs e)
    {
        if (InvoiceGrid.SelectedItem is not InvoiceListItem invoice) return;
        try
        {
            var receipt = _receipts.LoadReceipt(invoice.InvoiceNumber);
            var dialog = new Window
            {
                Title = $"فاکتور شماره {invoice.InvoiceNumberDisplay}", Owner = this,
                Width = 900, Height = 720, MinWidth = 720, MinHeight = 560,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = System.Windows.Media.Brushes.White,
                FlowDirection = FlowDirection.LeftToRight, FontFamily = FontFamily
            };
            var root = new DockPanel { Margin = new Thickness(22), LastChildFill = true };
            var heading = new StackPanel { FlowDirection = FlowDirection.RightToLeft };
            heading.Children.Add(new TextBlock { Text = $"فاکتور شماره {invoice.InvoiceNumberDisplay}", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.White, TextAlignment = TextAlignment.Center });
            heading.Children.Add(new TextBlock { Text = invoice.IsCancelled ? "لغوشده" : "فعال", FontSize = 13, Foreground = System.Windows.Media.Brushes.White, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 6, 0, 0) });
            var header = new Border { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(162, 59, 101)), CornerRadius = new CornerRadius(14), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 16), Child = heading };
            DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
            var footer = new StackPanel { FlowDirection = FlowDirection.RightToLeft, Margin = new Thickness(0, 14, 0, 0) };
            footer.Children.Add(new TextBlock { Text = $"جمع کالاها: {Money(receipt.SubtotalToman)} تومان     تخفیف: {Money(receipt.DiscountToman)} تومان     مبلغ نهایی: {Money(receipt.TotalToman)} تومان", FontSize = 14, FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 0, 0, 8) });
            footer.Children.Add(new TextBlock { Text = "روش‌های پرداخت: " + (receipt.Payments.Count == 0 ? "ثبت نشده" : string.Join("  |  ", receipt.Payments.Select(p => $"{p.Method}: {Money(p.AmountToman)} تومان"))), FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right });
            footer.Children.Add(new TextBlock { Text = $"ثبت: {invoice.CreatedAtDisplay}   |   ثبت‌کننده: {invoice.CreatedBy}   |   مشتری: {receipt.CustomerName ?? "مشتری ثبت‌نشده"}   |   موبایل: {receipt.CustomerMobile ?? "—"}", FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 8, 0, 0) });
            if (invoice.IsCancelled) footer.Children.Add(new TextBlock { Text = $"دلیل لغو: {invoice.CancellationReason ?? "—"}", Foreground = System.Windows.Media.Brushes.DarkRed, TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 8, 0, 0) });
            DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
            var grid = new DataGrid { ItemsSource = receipt.Items, AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, FlowDirection = FlowDirection.RightToLeft, HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, RowHeight = 42, FontSize = 13, BorderThickness = new Thickness(0), HorizontalGridLinesBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(238, 240, 243)) };
            grid.Columns.Add(new DataGridTextColumn { Header = "کالا", Binding = new System.Windows.Data.Binding("Name"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "سایز", Binding = new System.Windows.Data.Binding("Size"), Width = 80 });
            grid.Columns.Add(new DataGridTextColumn { Header = "رنگ", Binding = new System.Windows.Data.Binding("Color"), Width = 90 });
            grid.Columns.Add(new DataGridTextColumn { Header = "بارکد", Binding = new System.Windows.Data.Binding("Barcode"), Width = 140 });
            grid.Columns.Add(new DataGridTextColumn { Header = "تعداد", Binding = new System.Windows.Data.Binding("Quantity"), Width = 75 });
            grid.Columns.Add(new DataGridTextColumn { Header = "قیمت واحد", Binding = new System.Windows.Data.Binding("UnitPriceToman"), Width = 120 });
            grid.Columns.Add(new DataGridTextColumn { Header = "جمع", Binding = new System.Windows.Data.Binding("LineTotalToman"), Width = 120 });
            root.Children.Add(grid);
            var printableInvoice = new Border { Background = System.Windows.Media.Brushes.White, Child = root };
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = new Thickness(22, 0, 22, 18)
            };
            var saveButton = new Button
            {
                Content = "ذخیره فاکتور",
                MinWidth = 125,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 245, 247)),
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(150, 54, 93)),
                Margin = new Thickness(0, 0, 8, 0)
            };
            saveButton.Click += (_, _) =>
            {
                var safeInvoiceNumber = string.Concat(invoice.InvoiceNumber.Select(ch =>
                    Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                var saveDialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "ذخیره فاکتور",
                    Filter = "فاکتور قابل چاپ (HTML)|*.html",
                    DefaultExt = ".html",
                    AddExtension = true,
                    FileName = $"Invoice-{safeInvoiceNumber}.html"
                };
                if (saveDialog.ShowDialog(dialog) != true) return;
                try
                {
                    var html = InvoiceDocumentExportService.BuildHtml(receipt, invoice.CreatedAtDisplay,
                        invoice.CreatedBy, invoice.IsCancelled, invoice.CancellationReason);
                    File.WriteAllText(saveDialog.FileName, html, new UTF8Encoding(true));
                    MessageBox.Show(dialog, "فاکتور با موفقیت ذخیره شد.", "ذخیره فاکتور",
                        MessageBoxButton.OK, MessageBoxImage.Information,
                        MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(dialog, ex.Message, "خطا در ذخیره فاکتور",
                        MessageBoxButton.OK, MessageBoxImage.Warning,
                        MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
                }
            };
            var printInvoiceButton = new Button
            {
                Content = "چاپ فاکتور",
                MinWidth = 115,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(150, 54, 93)),
                Foreground = System.Windows.Media.Brushes.White
            };
            printInvoiceButton.Click += (_, _) =>
            {
                try
                {
                    var printerChoice = new Window
                    {
                        Title = "انتخاب چاپگر فاکتور",
                        Owner = dialog,
                        Width = 430,
                        Height = 190,
                        ResizeMode = ResizeMode.NoResize,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Background = System.Windows.Media.Brushes.White,
                        FlowDirection = FlowDirection.LeftToRight,
                        FontFamily = FontFamily
                    };
                    var choicePanel = new StackPanel
                    {
                        Margin = new Thickness(18),
                        FlowDirection = FlowDirection.RightToLeft
                    };
                    choicePanel.Children.Add(new TextBlock
                    {
                        Text = "فاکتور با کدام چاپگر چاپ شود؟",
                        FontSize = 15,
                        FontWeight = FontWeights.SemiBold,
                        TextAlignment = TextAlignment.Center,
                        Margin = new Thickness(0, 0, 0, 18)
                    });
                    var choiceButtons = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Center
                    };
                    var thermalButton = new Button
                    {
                        Content = "چاپگر حرارتی",
                        MinWidth = 135,
                        MinHeight = 38,
                        Margin = new Thickness(5)
                    };
                    thermalButton.Click += (_, _) => printerChoice.DialogResult = true;
                    var standardButton = new Button
                    {
                        Content = "چاپگر دوم",
                        MinWidth = 135,
                        MinHeight = 38,
                        Margin = new Thickness(5)
                    };
                    standardButton.Click += (_, _) => printerChoice.DialogResult = false;
                    choiceButtons.Children.Add(thermalButton);
                    choiceButtons.Children.Add(standardButton);
                    choicePanel.Children.Add(choiceButtons);
                    printerChoice.Content = choicePanel;

                    var selectedPrinter = printerChoice.ShowDialog();
                    if (selectedPrinter is null) return;

                    if (selectedPrinter.Value)
                    {
                        _receipts.PrintReceipt(invoice.InvoiceNumber, App.CurrentUser.Username);
                        MessageBox.Show(dialog, "فاکتور برای چاپگر حرارتی ارسال شد.", "چاپ فاکتور",
                            MessageBoxButton.OK, MessageBoxImage.Information,
                            MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
                    }
                    else
                    {
                        var printDialog = new PrintDialog();
                        if (printDialog.ShowDialog() == true)
                            printDialog.PrintVisual(printableInvoice, $"فاکتور {invoice.InvoiceNumberDisplay}");
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(dialog, ex.Message, "خطا در چاپ فاکتور",
                        MessageBoxButton.OK, MessageBoxImage.Warning,
                        MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
                }
            };
            var closeButton = new Button { Content = "بستن", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
            closeButton.Click += (_, _) => dialog.Close();
            actions.Children.Add(saveButton);
            actions.Children.Add(printInvoiceButton);
            actions.Children.Add(closeButton);
            var previewLayout = new DockPanel();
            DockPanel.SetDock(actions, Dock.Bottom);
            previewLayout.Children.Add(actions);
            previewLayout.Children.Add(printableInvoice);
            dialog.Content = previewLayout;
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "خطا در نمایش فاکتور", MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
        }
    }
    private void Print_Click(object sender, RoutedEventArgs e)
    {
        if (InvoiceGrid.SelectedItem is not InvoiceListItem invoice) return;
        try
        {
            _receipts.PrintReceipt(invoice.InvoiceNumber, App.CurrentUser.Username);
            MessageBox.Show(this, "رسید برای چاپ ارسال شد.", "چاپ مجدد", MessageBoxButton.OK, MessageBoxImage.Information,
                MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "خطا در چاپ رسید", MessageBoxButton.OK, MessageBoxImage.Warning,
                MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (InvoiceGrid.SelectedItem is not InvoiceListItem invoice || invoice.IsCancelled) return;
        var reason = AskCancellationReason();
        if (reason is null) return;
        if (MessageBox.Show(this, $"فاکتور {invoice.InvoiceNumber} لغو شود؟ موجودی اقلام به انبار بازمی‌گردد و این عملیات در سوابق ثبت می‌شود.",
            "تأیید لغو فاکتور", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No,
            MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading) != MessageBoxResult.Yes) return;
        try
        {
            _sales.CancelInvoice(invoice.InvoiceNumber, App.CurrentUser, reason);
            MessageBox.Show(this, "فاکتور با موفقیت لغو شد و سوابق آن حفظ شد.", "لغو فاکتور", MessageBoxButton.OK,
                MessageBoxImage.Information, MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
            RefreshInvoices();
            var updated = InvoiceRows.FirstOrDefault(x => x.InvoiceNumber == invoice.InvoiceNumber);
            if (updated is not null) { InvoiceGrid.SelectedItem = updated; LoadDetails(updated); }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "خطا در لغو فاکتور", MessageBoxButton.OK, MessageBoxImage.Warning,
                MessageBoxResult.OK, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
        }
    }

    private string? AskCancellationReason()
    {
        var dialog = new Window
        {
            Title = "دلیل لغو فاکتور", Owner = this, Width = 480, Height = 270,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = System.Windows.Media.Brushes.White, FlowDirection = FlowDirection.LeftToRight,
            FontFamily = FontFamily
        };
        var input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 95,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FlowDirection = FlowDirection.RightToLeft,
            TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 8, 0, 14), Padding = new Thickness(8) };
        var ok = new Button { Content = "ثبت دلیل و ادامه", Width = 140, Height = 38, Background =
            new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(150, 54, 93)),
            Foreground = System.Windows.Media.Brushes.White, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(input.Text)) dialog.DialogResult = true; };
        var panel = new StackPanel { Margin = new Thickness(18), FlowDirection = FlowDirection.RightToLeft };
        panel.Children.Add(new TextBlock { Text = "دلیل لغو الزامی است (حداکثر ۵۰۰ نویسه).", FontSize = 12 });
        panel.Children.Add(input);
        panel.Children.Add(ok);
        dialog.Content = panel;
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }
}
