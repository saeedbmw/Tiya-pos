using System.Globalization;
using System.Windows;
using TiyaPos;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class PersianTextDirectionConverterTests
{
    private readonly PersianTextDirectionConverter _converter = new();

    [Theory]
    [InlineData("فروش", FlowDirection.RightToLeft)]
    [InlineData("نام نمایشی", FlowDirection.RightToLeft)]
    [InlineData("تومان ۱۲۳", FlowDirection.RightToLeft)]
    [InlineData("مدیر QA", FlowDirection.RightToLeft)]
    [InlineData("TIYA POS", FlowDirection.LeftToRight)]
    [InlineData("qa_manager", FlowDirection.LeftToRight)]
    [InlineData("123456", FlowDirection.LeftToRight)]
    [InlineData("۱۲۳۴۵۶", FlowDirection.LeftToRight)]
    [InlineData("485,000 تومان", FlowDirection.LeftToRight)]
    [InlineData("", FlowDirection.LeftToRight)]
    public void Convert_uses_text_script_without_mirroring_layout(
        string text,
        FlowDirection expected)
    {
        var actual = _converter.Convert(
            text,
            typeof(FlowDirection),
            parameter: string.Empty,
            CultureInfo.InvariantCulture);

        Assert.Equal(expected, actual);
    }
}
