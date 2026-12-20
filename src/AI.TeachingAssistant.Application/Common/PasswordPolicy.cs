namespace AI.TeachingAssistant.Application.Common;

/// <summary>
/// Single source of truth for the email/password registration policy.
/// Login intentionally does not re-apply these rules so existing accounts stay usable.
/// </summary>
public static class PasswordPolicy
{
    public const int MinimumLength = 10;
    public const int MaximumLength = 128;

    // Persian copy shared by the server and the Blazor form.
    public const string MinimumLengthText = "۱۰";
    public const string LengthErrorMessage = "گذرواژه باید بین ۱۰ تا ۱۲۸ نویسه باشد.";
    public const string CompositionErrorMessage = "گذرواژه باید دست‌کم یک حرف و یک عدد داشته باشد.";
    public const string ConfirmationMismatchErrorMessage = "تکرار گذرواژه با گذرواژه یکسان نیست.";
}
