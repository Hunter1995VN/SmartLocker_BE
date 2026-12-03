using System.Text.RegularExpressions;

namespace Application.Common;

/// <summary>
/// Normalizes and validates user full names (letters and spaces only; rejects digits and special symbols).
/// </summary>
public static partial class FullNameValidator
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"^[\p{L}\s'\-]+$")]
    private static partial Regex ValidCharsRegex();

    public static (bool IsValid, string Normalized, string? ErrorMessage) ValidateAndNormalize(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return (false, string.Empty, "Họ và tên không được để trống.");

        var normalized = MultiSpaceRegex().Replace(rawName.Trim(), " ");
        if (normalized.Length < 2)
            return (false, normalized, "Họ và tên phải có ít nhất 2 ký tự.");

        if (normalized.Length > 100)
            return (false, normalized, "Họ và tên không được vượt quá 100 ký tự.");

        if (!ValidCharsRegex().IsMatch(normalized) || normalized.Count(char.IsLetter) < 2)
            return (false, normalized, "Họ và tên chỉ được chứa chữ cái và khoảng trắng, không được chứa số hoặc ký tự đặc biệt.");

        return (true, normalized, null);
    }
}
