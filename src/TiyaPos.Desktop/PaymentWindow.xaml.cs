using System.Globalization;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using TiyaPos.Services;

namespace TiyaPos;

public sealed record PaymentAllocation(string Method, long AmountToman, string? MethodId = null);

public partial class PaymentWindow : Window
{
    private readonly long _total;
    private readonly List<(PaymentMethod Method, TextBox Amount)> _rows = [];
    private (PaymentMethod Method, TextBox Amount)? _creditOffsetSource;
    private long _appliedCreditAmount;
    private readonly Dictionary<TextBox, long> _lastValidAmounts = new();
    public IReadOnlyList<PaymentAllocation> Allocations { get; private set; } = [];

    public PaymentWindow(long total, PosDatabase database)
    {
        InitializeComponent();
        WindowLayoutService.ApplyFixed(this, 760, 760);
        _total = total;
        var methods = new PaymentMethodService(database).GetActive();
        if (methods.Count == 0) throw new InvalidOperationException("هیچ روش پرداخت فعالی تعریف نشده است؛ مدیر باید حداقل یک روش را فعال کند.");
        TotalText.Text = $"مبلغ قابل پرداخت: {Money(total)} تومان";
        foreach (var method in methods)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            var label = new TextBlock { Text = method.Title, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var amount = new TextBox { Margin = new Thickness(4), Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center, Text = "0", FlowDirection = FlowDirection.LeftToRight, TextAlignment = TextAlignment.Left, HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 38 };
            Grid.SetColumn(amount, 1); row.Children.Add(label); row.Children.Add(amount);
            PaymentRows.Children.Add(row);
            _rows.Add((method, amount)); FormatAmount(amount);
            _lastValidAmounts[amount] = 0;
            amount.TextChanged += (_, _) =>
            {
                if (_formatting || _balancing) return;
                if (_initialized && TryParseAmount(amount.Text, out var enteredAmount))
                {
                    var maximum = GetMaximumAllowedAmount((method, amount));
                    if (enteredAmount > maximum)
                    {
                        SystemSounds.Exclamation.Play();
                        var previous = _lastValidAmounts.TryGetValue(amount, out var lastValid) ? lastValid : 0L;
                        _balancing = true;
                        try
                        {
                            amount.Text = previous.ToString(CultureInfo.InvariantCulture);
                            FormatAmount(amount);
                            amount.CaretIndex = amount.Text.Length;
                        }
                        finally { _balancing = false; }
                        ShowAmountLimitWarning(maximum);
                        UpdateAllocated();
                        return;
                    }
                }
                FormatAmount(amount);
                if (_initialized && method.MethodGroup == "store_credit")
                    ApplyStoreCreditAdjustment();
                else if (_initialized && (method.MethodId == "cash" || method.MethodId == "card_transfer"))
                    RebalanceCardToRemaining();
                if (TryParseAmount(amount.Text, out var acceptedAmount))
                    _lastValidAmounts[amount] = acceptedAmount;
                UpdateAllocated();
            };
            amount.PreviewTextInput += (_, e) =>
            {
                if (!_initialized) return;
                var currentRow = _rows.First(x => ReferenceEquals(x.Amount, amount));
                var maximum = GetMaximumAllowedAmount(currentRow);
                if (WouldExceedAmountLimit(amount.Text, amount.SelectionStart, amount.SelectionLength, e.Text, maximum, out var proposedAmount))
                {
                    e.Handled = true;
                    ShowAmountLimitWarning(maximum);
                }
            };
            DataObject.AddPastingHandler(amount, (_, e) =>
            {
                if (!_initialized) return;
                var pasted = e.DataObject.GetData(DataFormats.UnicodeText) as string
                    ?? e.DataObject.GetData(DataFormats.Text) as string
                    ?? string.Empty;
                var currentRow = _rows.First(x => ReferenceEquals(x.Amount, amount));
                var maximum = GetMaximumAllowedAmount(currentRow);
                if (WouldExceedAmountLimit(amount.Text, amount.SelectionStart, amount.SelectionLength, pasted, maximum, out var proposedAmount))
                {
                    e.CancelCommand();
                    ShowAmountLimitWarning(maximum);
                }
            });            if (method.MethodGroup == "store_credit")
                amount.LostFocus += (_, _) => { if (_initialized) { ApplyStoreCreditAdjustment(); UpdateAllocated(); } };
        }
        var defaultRow = _rows.FirstOrDefault(x => x.Method.MethodGroup == "card"); if (defaultRow.Amount is not null) defaultRow.Amount.Text = total.ToString(CultureInfo.InvariantCulture); else if (_rows.Count > 0) _rows[0].Amount.Text = total.ToString(CultureInfo.InvariantCulture);
        foreach (var row in _rows) if (TryParseAmount(row.Amount.Text, out var initialAmount)) _lastValidAmounts[row.Amount] = initialAmount;
        HintText.Text = "مبلغ فاکتور را می‌توانید بین هر تعداد روش فعال تقسیم کنید. روش‌های اعتباری ارائه‌دهنده در این نسخه به‌صورت دستی ثبت می‌شوند و ثبت آن‌ها به معنی تأیید یا تسویه خودکار ارائه‌دهنده نیست.";
        _initialized = true;
        UpdateAllocated();
    }

    private bool _formatting; private bool _balancing; private bool _initialized;
    private void FormatAmount(TextBox box)
    {
        if(_formatting) return;
        var raw=box.Text; var digits=new string(raw.Where(char.IsDigit).Select(ch => (char)('0'+(int)char.GetNumericValue(ch))).ToArray());
        if(raw.Any(ch=>!char.IsDigit(ch)&&ch!=','&&ch!='٬')||digits.Length==0) return;
        var normalized=digits.TrimStart('0'); if(normalized.Length==0) normalized="0";
        if(!long.TryParse(normalized,NumberStyles.None,CultureInfo.InvariantCulture,out var n))return;
        var grouped=n.ToString("N0",CultureInfo.InvariantCulture); var next=string.Concat(grouped.Select(ch=>ch==','?'٬':ch>='0'&&ch<='9'?(char)('۰'+ch-'0'):ch)); if(next==raw)return;
        int before=raw.Take(box.SelectionStart).Count(char.IsDigit); int newPos=0,count=0;
        while(newPos<next.Length && count<before){if(char.IsDigit(next[newPos]))count++;newPos++;}
        _formatting=true;box.Text=next;box.SelectionStart=newPos;_formatting=false;
    }

    internal static bool TryParseAmount(string? input, out long amount)
    {
        amount = 0;
        if (string.IsNullOrWhiteSpace(input)) return true;

        var value = input.Trim();
        var hasAsciiSeparator = value.Contains(',');
        var hasArabicSeparator = value.Contains('\u066C');
        if (hasAsciiSeparator && hasArabicSeparator) return false;

        var separator = hasAsciiSeparator ? ',' : hasArabicSeparator ? '\u066C' : '\0';
        var groups = separator == '\0' ? new[] { value } : value.Split(separator);
        if (groups.Length > 1 && (groups[0].Length is < 1 or > 3 ||
            groups.Skip(1).Any(group => group.Length != 3))) return false;

        var digits = new List<char>(value.Length);
        foreach (var group in groups)
        foreach (var source in group)
        {
            var digit = source switch
            {
                >= '\u06F0' and <= '\u06F9' => (char)('0' + source - '\u06F0'),
                >= '\u0660' and <= '\u0669' => (char)('0' + source - '\u0660'),
                _ => source
            };
            if (digit is < '0' or > '9') return false;
            digits.Add(digit);
        }

        return digits.Count > 0 &&
            long.TryParse(new string(digits.ToArray()), NumberStyles.None, CultureInfo.InvariantCulture, out amount);
    }

    internal static bool TrySumAmounts(IEnumerable<long> amounts, out long total)
    {
        total = 0;
        try
        {
            foreach (var amount in amounts) total = checked(total + amount);
            return true;
        }
        catch (OverflowException)
        {
            total = 0;
            return false;
        }
    }

    internal static string? SelectCreditOffsetMethodId(IEnumerable<(string MethodId, string MethodGroup, long Amount)> methods, long creditAmount)
    {
        if (creditAmount <= 0) return null;
        var candidates = methods.Where(x => x.Amount >= creditAmount).ToArray();
        return candidates.FirstOrDefault(x => x.MethodId == "card").MethodId
            ?? candidates.FirstOrDefault(x => x.MethodId == "card_transfer").MethodId
            ?? candidates.FirstOrDefault(x => x.MethodGroup == "cash").MethodId;
    }

    internal static bool TryCalculateCreditOffset(
        IEnumerable<(string MethodId, string MethodGroup, long Amount)> methods,
        long creditAmount,
        out string? sourceMethodId,
        out long remainingAmount)
    {
        var selectedMethodId = SelectCreditOffsetMethodId(methods, creditAmount);
        sourceMethodId = selectedMethodId;
        remainingAmount = 0;
        if (selectedMethodId is null) return false;
        var source = methods.First(x => x.MethodId == selectedMethodId);
        remainingAmount = source.Amount - creditAmount;
        return true;
    }

    internal static bool TryCalculateCreditOffsetDelta(
        IEnumerable<(string MethodId, string MethodGroup, long Amount)> methods,
        long delta,
        string? existingSourceMethodId,
        out string? sourceMethodId,
        out long remainingAmount)
    {
        var available = methods.ToArray();
        if (delta <= 0) { sourceMethodId = null; remainingAmount = 0; return false; }
        if (!string.IsNullOrWhiteSpace(existingSourceMethodId))
        {
            var existing = available.FirstOrDefault(x => x.MethodId == existingSourceMethodId);
            sourceMethodId = existing.MethodId;
            remainingAmount = 0;
            if (sourceMethodId is null || existing.Amount < delta) return false;
            remainingAmount = existing.Amount - delta;
            return true;
        }
        return TryCalculateCreditOffset(available, delta, out sourceMethodId, out remainingAmount);
    }

    private void ApplyStoreCreditAdjustment()
    {
        var creditRow = _rows.FirstOrDefault(x => x.Method.MethodGroup == "store_credit");
        if (creditRow.Amount is null || !TryParseAmount(creditRow.Amount.Text, out var creditAmount)) return;
        var delta = creditAmount - _appliedCreditAmount;
        if (delta == 0) return;

        if (delta > 0)
        {
            var values = new List<(string MethodId, string MethodGroup, long Amount)>();
            foreach (var row in _rows)
            {
                if (row.Method.MethodGroup == "store_credit" || row.Method.MethodGroup == "provider_credit") continue;
                if (!TryParseAmount(row.Amount.Text, out var amount)) return;
                values.Add((row.Method.MethodId, row.Method.MethodGroup, amount));
            }
            var preferredSourceId = _creditOffsetSource?.Method.MethodId;
            if (!TryCalculateCreditOffsetDelta(values, delta, preferredSourceId, out var sourceId, out var remainingAmount))
            {
                HintText.Text = preferredSourceId is not null
                    ? $"برای افزایش نسیه، مبلغ باقی‌مانده روش «{_creditOffsetSource!.Value.Method.Title}» کافی نیست؛ مبلغ‌ها را دستی تنظیم کنید."
                    : "برای کسر کامل مبلغ نسیه، هیچ‌یک از روش‌های کارت‌خوان، کارت‌به‌کارت یا نقدی به‌تنهایی موجودی کافی ندارد؛ مبلغ‌ها را دستی تنظیم کنید.";
                return;
            }
            var source = _rows.First(x => x.Method.MethodId == sourceId);
            _creditOffsetSource = source;
            _balancing = true;
            try { source.Amount.Text = remainingAmount.ToString(CultureInfo.InvariantCulture); FormatAmount(source.Amount); _lastValidAmounts[source.Amount] = remainingAmount; }
            finally { _balancing = false; }
            _appliedCreditAmount = creditAmount;
        }
        else
        {
            var refund = -delta;
            if (_creditOffsetSource is { } existingSource &&
                TryParseAmount(existingSource.Amount.Text, out var currentAmount) &&
                currentAmount <= long.MaxValue - refund)
            {
                _balancing = true;
                try { existingSource.Amount.Text = (currentAmount + refund).ToString(CultureInfo.InvariantCulture); FormatAmount(existingSource.Amount); _lastValidAmounts[existingSource.Amount] = currentAmount + refund; }
                finally { _balancing = false; }
            }
            _appliedCreditAmount = creditAmount;
            if (creditAmount == 0) _creditOffsetSource = null;
        }
        if (_creditOffsetSource is { } selectedSource)
            HintText.Text = $"مبلغ نسیه فقط از روش «{selectedSource.Method.Title}» کسر می‌شود. مبالغ را در صورت نیاز می‌توانید دستی ویرایش کنید.";
    }

    internal static bool WouldExceedAmountLimit(
        string currentText,
        int selectionStart,
        int selectionLength,
        string incomingText,
        long maximum,
        out long proposedAmount)
    {
        var start = Math.Clamp(selectionStart, 0, currentText.Length);
        var length = Math.Clamp(selectionLength, 0, currentText.Length - start);
        var candidate = currentText.Remove(start, length).Insert(start, incomingText);
        var digits = new string(candidate
            .Where(char.IsDigit)
            .Select(ch => (char)('0' + (int)char.GetNumericValue(ch)))
            .ToArray());

        proposedAmount = 0;
        if (digits.Length == 0) return false;
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out proposedAmount))
        {
            proposedAmount = long.MaxValue;
            return true;
        }

        return proposedAmount > Math.Max(0, maximum);
    }

    private void ShowAmountLimitWarning(long maximum)
    {
        SystemSounds.Exclamation.Play();
        MessageBox.Show("\u0645\u0628\u0644\u063a\u0020\u0648\u0627\u0631\u062f\u0634\u062f\u0647\u0020\u0646\u0645\u06cc\u200c\u062a\u0648\u0627\u0646\u062f\u0020\u0627\u0632\u0020\u062c\u0645\u0639\u0020\u0641\u0627\u06a9\u062a\u0648\u0631\u0020\u0628\u06cc\u0634\u062a\u0631\u0020\u0628\u0627\u0634\u062f\u002e" + Environment.NewLine +
            "\u062d\u062f\u0627\u06a9\u062b\u0631\u0020\u0645\u0628\u0644\u063a\u0020\u0645\u062c\u0627\u0632\u003a\u0020" + Money(maximum) + " \u062a\u0648\u0645\u0627\u0646",
            "\u0647\u0634\u062f\u0627\u0631\u0020\u0645\u0628\u0644\u063a\u0020\u067e\u0631\u062f\u0627\u062e\u062a",
            MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK,
            MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
    }
    internal static long ClampAmountToMaximum(long amount, long maximum) =>
        Math.Min(Math.Max(0, amount), Math.Max(0, maximum));

    private long GetMaximumAllowedAmount((PaymentMethod Method, TextBox Amount) currentRow)
    {
        if (currentRow.Method.MethodGroup == "store_credit")
        {
            long availableSourceAmount;
            if (_creditOffsetSource is { } selectedSource &&
                TryParseAmount(selectedSource.Amount.Text, out var remainingSourceAmount))
            {
                availableSourceAmount = remainingSourceAmount > long.MaxValue - _appliedCreditAmount
                    ? long.MaxValue
                    : remainingSourceAmount + _appliedCreditAmount;
            }
            else
            {
                availableSourceAmount = _rows
                    .Where(x => x.Method.MethodGroup != "store_credit" && x.Method.MethodGroup != "provider_credit")
                    .Select(x => TryParseAmount(x.Amount.Text, out var value) ? value : 0L)
                    .DefaultIfEmpty(0L)
                    .Max();
            }
            return Math.Min(_total, availableSourceAmount);
        }
        if (currentRow.Method.MethodId == "cash" || currentRow.Method.MethodId == "card_transfer")
        {
            var otherManualAmounts = _rows
                .Where(x => x.Amount != currentRow.Amount && x.Method.MethodId != "card")
                .Select(x => TryParseAmount(x.Amount.Text, out var value) ? value : 0L);
            return TryCalculateRemainingAmount(_total, otherManualAmounts, out var remaining) ? remaining : 0L;
        }
        if (currentRow.Method.MethodId == "card")
        {
            var otherAmounts = _rows
                .Where(x => x.Amount != currentRow.Amount)
                .Select(x => TryParseAmount(x.Amount.Text, out var value) ? value : 0L);
            return TryCalculateRemainingAmount(_total, otherAmounts, out var remaining) ? remaining : 0L;
        }
        return _total;
    }

    internal static bool TryCalculateRemainingAmount(long total, IEnumerable<long> allocatedElsewhere, out long remaining)
    {
        remaining = 0;
        if (total < 0 || !TrySumAmounts(allocatedElsewhere, out var allocated) || allocated > total)
            return false;
        remaining = total - allocated;
        return true;
    }

    private void RebalanceCardToRemaining()
    {
        var cardRow = _rows.FirstOrDefault(x => x.Method.MethodId == "card");
        if (cardRow.Amount is null) return;
        var otherAmounts = _rows
            .Where(x => x.Method.MethodId != "card")
            .Select(x => TryParseAmount(x.Amount.Text, out var value) ? value : 0L);
        if (!TryCalculateRemainingAmount(_total, otherAmounts, out var remaining)) return;
        _balancing = true;
        try
        {
            cardRow.Amount.Text = remaining.ToString(CultureInfo.InvariantCulture);
            FormatAmount(cardRow.Amount);
            _lastValidAmounts[cardRow.Amount] = remaining;
        }
        finally { _balancing = false; }
    }
    private void UpdateAllocated()
    {
        var amounts = new List<long>(_rows.Count);
        foreach (var row in _rows)
        {
            if (!TryParseAmount(row.Amount.Text, out var amount))
            {
                AllocatedText.Text = "مبلغ نامعتبر";
                return;
            }
            amounts.Add(amount);
        }
        if (!TrySumAmounts(amounts, out var total))
        {
            AllocatedText.Text = "مجموع مبالغ خارج از محدوده مجاز";
            return;
        }
        AllocatedText.Text = $"{Money(total)} تومان";
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        ApplyStoreCreditAdjustment();
        UpdateAllocated();
        var values = new List<PaymentAllocation>();
        foreach (var row in _rows)
        {
            if (!TryParseAmount(row.Amount.Text, out var amount))
            {
                MessageBox.Show("مبلغ واردشده معتبر نیست. فقط عدد صحیح و جداکننده هزارگان مجاز است.",
                    "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
                row.Amount.Focus();
                return;
            }
            if (amount > 0) values.Add(new PaymentAllocation(row.Method.Title, amount, row.Method.MethodId));
        }
        if (!TrySumAmounts(values.Select(x => x.AmountToman), out var sum))
        {
            MessageBox.Show("مجموع مبالغ از محدوده مجاز بیشتر است.", "کنترل پرداخت",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (sum != _total)
        {
            MessageBox.Show($"مجموع روش‌های پرداخت باید دقیقاً برابر مبلغ فاکتور باشد.\nاختلاف: {Money(Math.Abs(_total - sum))} تومان",
                "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (values.Count == 0 && _total != 0) return;
        Allocations = values;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private static string Money(long value) => string.Concat(value.ToString("N0", CultureInfo.InvariantCulture).Select(ch=>ch==','?'٬':ch>='0'&&ch<='9'?(char)('۰'+ch-'0'):ch));
}