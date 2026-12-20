using AI.TeachingAssistant.Application.Common;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class PasswordPolicyTests
{
    private const string PersianDigits = "۰۱۲۳۴۵۶۷۸۹";

    [Fact]
    public void Persian_copy_matches_numeric_bounds()
    {
        Assert.Equal(PasswordPolicy.MinimumLengthText, ToPersianDigits(PasswordPolicy.MinimumLength));
        Assert.Contains(ToPersianDigits(PasswordPolicy.MinimumLength), PasswordPolicy.LengthErrorMessage);
        Assert.Contains(ToPersianDigits(PasswordPolicy.MaximumLength), PasswordPolicy.LengthErrorMessage);
    }

    [Fact]
    public void Bounds_are_within_the_supported_range()
    {
        Assert.True(PasswordPolicy.MinimumLength > 0);
        Assert.True(PasswordPolicy.MaximumLength > PasswordPolicy.MinimumLength);
    }

    private static string ToPersianDigits(int value) =>
        string.Concat(value.ToString().Select(c => PersianDigits[c - '0']));
}
