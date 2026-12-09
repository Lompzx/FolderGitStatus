using System;
using System.Drawing;
using System.Globalization;
using System.Linq;

namespace FolderGitStatus
{
    /// <summary>
    /// Colors as text, for Unified Settings, which has no color type: "#RRGGBB" ("#AARRGGBB" when
    /// not opaque). Also reads what the legacy options page saved ("229, 83, 75") and color names.
    /// </summary>
    internal static class ColorText
    {
        public static string Format(Color color) =>
            color.A == 255
                ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
                : $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

        /// <returns>The color, or null if the text is not one.</returns>
        public static Color? Parse(string text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            var hex = text.StartsWith("#", StringComparison.Ordinal) ? text.Substring(1) : text;
            if ((hex.Length == 6 || hex.Length == 8) &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                return hex.Length == 6
                    ? Color.FromArgb(255, (int)(value >> 16) & 0xFF, (int)(value >> 8) & 0xFF, (int)value & 0xFF)
                    : Color.FromArgb((int)(value >> 24) & 0xFF, (int)(value >> 16) & 0xFF, (int)(value >> 8) & 0xFF, (int)value & 0xFF);
            }

            var parts = text.Split(',');
            if (parts.Length == 3 || parts.Length == 4)
            {
                var numbers = parts.Select(p => int.TryParse(p.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1).ToArray();
                if (numbers.All(n => n >= 0 && n <= 255))
                {
                    return numbers.Length == 3
                        ? Color.FromArgb(numbers[0], numbers[1], numbers[2])
                        : Color.FromArgb(numbers[0], numbers[1], numbers[2], numbers[3]);
                }

                return null;
            }

            var named = Color.FromName(text);
            return named.IsKnownColor ? Color.FromArgb(named.ToArgb()) : (Color?)null;
        }
    }
}
