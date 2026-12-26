namespace TiyaPos.Services;

public static class SalesRecoveryLinePolicy
{
    public static IReadOnlyList<(long VariantId, int Quantity)> Normalize(IEnumerable<(long VariantId, int Quantity)> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var source = lines.ToArray();
        if (source.Any(x => x.VariantId <= 0 || x.Quantity <= 0))
            throw new InvalidOperationException("اطلاعات شناسه کالا یا تعداد در سبد بازیابی معتبر نیست.");

        try
        {
            return source
                .GroupBy(x => x.VariantId)
                .Select(group => (VariantId: group.Key, Quantity: checked(group.Sum(x => x.Quantity))))
                .ToArray();
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("مجموع تعداد کالای تکراری در اطلاعات بازیابی بیش از حد مجاز است.");
        }
    }
}
