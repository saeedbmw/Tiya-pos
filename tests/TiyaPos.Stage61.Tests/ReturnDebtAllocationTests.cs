using TiyaPos.Models;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class ReturnDebtAllocationTests
{
    [Theory]
    [InlineData(500, 1000, 1000, 500, 0)]
    [InlineData(1000, 1000, 1000, 1000, 0)]
    [InlineData(1500, 1000, 1000, 1000, 500)]
    [InlineData(1500, 0, 0, 0, 1500)]
    [InlineData(0, 1000, 1000, 0, 0)]
    [InlineData(0, 0, 0, 0, 0)]
    public void Calculate_splits_return_between_debt_and_excess(
        long returnable, long debt, long expectedDebtBefore, long expectedApplied, long expectedExcess)
    {
        var result = ReturnDebtAllocation.Calculate(returnable, debt);

        Assert.Equal(expectedDebtBefore, result.DebtBeforeToman);
        Assert.Equal(expectedApplied, result.DebtAppliedToman);
        Assert.Equal(expectedExcess, result.ExcessToman);
        Assert.Equal(returnable, checked(result.DebtAppliedToman + result.ExcessToman));
        Assert.InRange(result.DebtAppliedToman, 0, debt);
    }

    [Fact]
    public void Calculate_rejects_negative_return()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ReturnDebtAllocation.Calculate(-1, 100));
    }

    [Fact]
    public void Calculate_rejects_negative_debt()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ReturnDebtAllocation.Calculate(100, -1));
    }

    [Fact]
    public void Calculate_handles_maximum_long_without_overflow()
    {
        var result = ReturnDebtAllocation.Calculate(long.MaxValue, 0);
        Assert.Equal(long.MaxValue, result.ExcessToman);
        Assert.Equal(0, result.DebtAppliedToman);
    }
}