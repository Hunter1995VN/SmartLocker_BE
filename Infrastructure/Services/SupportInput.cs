namespace Infrastructure.Services;

public static class SupportInput
{
    public static bool IsContact(string? contact)
    {
        if (string.IsNullOrWhiteSpace(contact) || contact.Length > 255) return false;
        var value = contact.Trim();
        if (value.Contains('@')) return System.Net.Mail.MailAddress.TryCreate(value, out var mail) && mail.Address == value;
        // Số điện thoại: tối đa một dấu + ở đầu, 8–15 chữ số, chỉ cho phép dấu cách, ngoặc, chấm, gạch nối làm phân cách.
        var digits = value.Count(char.IsAsciiDigit);
        return value.Length <= 30 && digits is >= 8 and <= 15
            && System.Text.RegularExpressions.Regex.IsMatch(value, @"^\+?[0-9(][0-9 ().-]*$");
    }
    public static bool IsJpeg(string? data, int maxBytes)
    {
        const string prefix = "data:image/jpeg;base64,";
        if (data == null || !data.StartsWith(prefix, StringComparison.Ordinal) || data.Length > prefix.Length + 4 * ((maxBytes + 2) / 3)) return false;
        try
        {
            var bytes = Convert.FromBase64String(data[prefix.Length..]);
            if (bytes.Length < 20 || bytes.Length > maxBytes || bytes[0] != 0xff || bytes[1] != 0xd8 || bytes[^2] != 0xff || bytes[^1] != 0xd9) return false;
            var hasDimensions = false;
            for (var i = 2; i + 3 < bytes.Length;)
            {
                if (bytes[i++] != 0xff) return false;
                while (i < bytes.Length && bytes[i] == 0xff) i++;
                if (i + 2 >= bytes.Length) return false;
                var marker = bytes[i++];
                var length = (bytes[i] << 8) | bytes[i + 1];
                if (length < 2 || i + length > bytes.Length) return false;
                if (marker is 0xc0 or 0xc1 or 0xc2)
                {
                    if (length < 8 || ((bytes[i + 3] << 8) | bytes[i + 4]) == 0 || ((bytes[i + 5] << 8) | bytes[i + 6]) == 0) return false;
                    hasDimensions = true;
                }
                if (marker == 0xda) return hasDimensions && i + length < bytes.Length - 2;
                i += length;
            }
            return false;
        }
        catch (FormatException) { return false; }
    }

    public static bool IsPng(string? data, int maxBytes)
    {
        const string prefix = "data:image/png;base64,";
        if (data == null || !data.StartsWith(prefix, StringComparison.Ordinal) || data.Length > prefix.Length + 4 * ((maxBytes + 2) / 3)) return false;
        try
        {
            var bytes = Convert.FromBase64String(data[prefix.Length..]);
            // PNG signature (8) + IHDR length/type/data/crc (25) + IEND (12) = 45 bytes minimum
            if (bytes.Length < 45 || bytes.Length > maxBytes) return false;
            ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
            if (!bytes.AsSpan(0, 8).SequenceEqual(sig)) return false;
            // First chunk must be IHDR (length 13, type 'IHDR', non-zero width/height)
            var ihdrLen = (bytes[8] << 24) | (bytes[9] << 16) | (bytes[10] << 8) | bytes[11];
            if (ihdrLen != 13 || bytes[12] != 'I' || bytes[13] != 'H' || bytes[14] != 'D' || bytes[15] != 'R') return false;
            var width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            if (width <= 0 || height <= 0) return false;
            // Must end with IEND chunk
            ReadOnlySpan<byte> iend = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4e, 0x44, 0xae, 0x42, 0x60, 0x82];
            return bytes.AsSpan(bytes.Length - 12, 12).SequenceEqual(iend);
        }
        catch (FormatException) { return false; }
    }

    public static bool IsSupportedImage(string? data, int maxBytes)
        => IsJpeg(data, maxBytes) || IsPng(data, maxBytes);
}
