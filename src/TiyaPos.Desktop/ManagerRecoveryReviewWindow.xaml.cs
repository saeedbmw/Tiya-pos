using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TiyaPos.Services;

namespace TiyaPos;

public sealed class ManagerRecoveryReviewWindow : Window
{
    private readonly RecoveryCacheService _recovery;
    private readonly ListBox _items = new() { MinWidth = 340 };
    private readonly TextBox _details = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new System.Windows.Media.FontFamily("Consolas")
    };
    private IReadOnlyList<RecoverySnapshot> _snapshots = [];
    private RecoverySnapshot? _selectedSnapshot;
    private readonly TextBox _reviewNote = new()
    {
        MinHeight = 62, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        ToolTip = "یادداشت مدیر؛ بین ۱۰ تا ۱۰۰۰ نویسه"
    };
    private readonly Button _saveNoteButton = new()
    {
        Content = "ثبت یادداشت حسابرسی", Padding = new Thickness(16,10,16,10),
        Margin = new Thickness(12,0,0,0), VerticalAlignment = VerticalAlignment.Stretch,
        IsEnabled = false
    };

    public ManagerRecoveryReviewWindow(RecoveryCacheService recovery)
    {
        _recovery = recovery;
        Title = "تطبیق عملیات بازیابی‌نشده | فقط مدیر";
        Width = 1050; Height = 680; MinWidth = 780; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FlowDirection = FlowDirection.RightToLeft;
        var root = new DockPanel { Margin = new Thickness(16) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,12) };
        header.Children.Add(new TextBlock
        {
            Text = "عملیات مالی نیمه‌تمام — فقط مشاهده، بدون حذف یا آزادسازی خودکار",
            FontSize = 17, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center
        });
        var refresh = new Button { Content = "به‌روزرسانی", Padding = new Thickness(14,7,14,7), Margin = new Thickness(16,0,0,0) };
        refresh.Click += (_, _) => LoadItems();
        header.Children.Add(refresh);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);

        var reviewPanel = new Grid { Margin = new Thickness(0,12,0,0) };
        reviewPanel.ColumnDefinitions.Add(new ColumnDefinition());
        reviewPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _saveNoteButton.Click += (_, _) => SaveReviewNote();
        Grid.SetColumn(_saveNoteButton, 1);
        reviewPanel.Children.Add(_reviewNote);
        reviewPanel.Children.Add(_saveNoteButton);
        DockPanel.SetDock(reviewPanel, Dock.Bottom); root.Children.Add(reviewPanel);

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        Grid.SetColumn(_items, 0); Grid.SetColumn(_details, 1);
        _items.SelectionChanged += (_, _) => ShowSelected();
        split.Children.Add(_items); split.Children.Add(_details);
        root.Children.Add(split);
        Content = root;
        LoadItems();
    }

    private void LoadItems()
    {
        _selectedSnapshot = null;
        _saveNoteButton.IsEnabled = false;
        _reviewNote.Clear();
        _snapshots = _recovery.ListPending()
            .Where(x => x.OperationType == "sales-cart")
            .ToArray();
        _items.ItemsSource = _snapshots.Select(x =>
            $"{x.UpdatedAt.ToLocalTime():yyyy/MM/dd HH:mm:ss} | {x.CacheKey}").ToArray();
        _details.Text = _snapshots.Count == 0
            ? "هیچ عملیات فروش بازیابی‌نشده‌ای پیدا نشد."
            : "یک مورد را از فهرست انتخاب کنید تا جزئیات آن نمایش داده شود.";
        if (_items.Items.Count > 0) _items.SelectedIndex = 0;
    }

    private void ShowSelected()
    {
        if (_items.SelectedIndex < 0 || _items.SelectedIndex >= _snapshots.Count)
        {
            _selectedSnapshot = null;
            _saveNoteButton.IsEnabled = false;
            _reviewNote.Clear();
            _details.Text = _snapshots.Count == 0
                ? "هیچ عملیات فروش بازیابی‌نشده‌ای پیدا نشد."
                : "یک مورد را از فهرست انتخاب کنید تا جزئیات آن نمایش داده شود.";
            return;
        }
        var snapshot = _snapshots[_items.SelectedIndex];
        var previousCacheKey = _selectedSnapshot?.CacheKey;
        _selectedSnapshot = snapshot;
        _saveNoteButton.IsEnabled = true;
        // A draft note belongs to exactly one selected recovery operation. Never carry it
        // across a selection change where it could be accidentally attached to another sale.
        if (!string.Equals(previousCacheKey, snapshot.CacheKey, StringComparison.Ordinal))
            _reviewNote.Clear();
        var output = new StringBuilder();
        output.AppendLine("شناسه ذخیره: " + snapshot.CacheKey);
        output.AppendLine("نوع عملیات: " + snapshot.OperationType);
        output.AppendLine("آخرین ذخیره: " + snapshot.UpdatedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss"));
        output.AppendLine();
        try
        {
            using var json = JsonDocument.Parse(snapshot.PayloadJson);
            var root = json.RootElement;
            if (root.TryGetProperty("Lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
            {
                output.AppendLine("اقلام ذخیره‌شده:");
                foreach (var line in lines.EnumerateArray())
                    output.AppendLine($"  شناسه تنوع: {Get(line, "VariantId")} | تعداد: {Get(line, "Quantity")}");
            }
            output.AppendLine("تخفیف (تومان): " + Get(root, "DiscountToman"));
            output.AppendLine("شناسه عملیات: " + Get(root, "OperationKey"));
            output.AppendLine("شناسه مشتری: " + Get(root, "CustomerId"));
            output.AppendLine("مبلغ تلاش کارتخوان (تومان): " + Get(root, "PendingManualAmount"));
            output.AppendLine("شماره پیگیری ثبت‌شده: " + Get(root, "PendingManualReference"));
            output.AppendLine();
            output.AppendLine("JSON کامل:");
            output.AppendLine(snapshot.PayloadJson);
        }
        catch (Exception ex)
        {
            output.AppendLine("خواندن جزئیات ممکن نیست؛ داده اصلی حفظ شده است.");
            output.AppendLine(ex.Message);
        }
        _details.Text = output.ToString();
    }

    private void SaveReviewNote()
    {
        if (!App.CurrentUser.IsManager)
        {
            MessageBox.Show("ثبت یادداشت تطبیق فقط برای مدیر مجاز است.");
            return;
        }
        if (_selectedSnapshot is null)
        {
            MessageBox.Show("ابتدا یک عملیات بازیابی‌نشده را انتخاب کنید.");
            return;
        }
        try
        {
            new RecoveryReviewService(App.Database).RecordReviewNote(App.CurrentUser, _selectedSnapshot, _reviewNote.Text);
            MessageBox.Show("یادداشت مدیر در سابقه حسابرسی ثبت شد. اطلاعات بازیابی و وضعیت فروش تغییری نکرد.");
            _reviewNote.Clear();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "ثبت یادداشت ناموفق بود", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string Get(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.ToString() : "ثبت نشده";
}
