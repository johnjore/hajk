//AI-REVIEWED 2026-12-26 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using System.Text;

namespace hajk
{
    /// <summary>
    /// Creates file names that are safe on Android and on Windows, where the file may end up.
    /// </summary>
    public static class FileNameSanitizer
    {
        //Limit the length, 100 characters is safe. 255 would leave no room for a path or an extension
        private const int MaxLength = 100;

        //Device names Windows does not allow as a file name
        private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        //Path.GetInvalidFileNameChars() only has '/' and '\0' on Android, so the Windows ones are listed here
        private static readonly char[] UnsafeFileNameChars = ['<', '>', ':', '"', '|', '?', '*'];

        /// <summary>
        /// Makes the name safe to use as a file name. Path separators become '_', other unsafe characters are removed.
        /// A name is not cut at a dot, so "Mt. Buller" stays as it is. Use <see cref="RemoveExtension"/> first if the name can have an extension.
        /// </summary>
        /// <param name="input">The name to sanitize</param>
        /// <param name="fallback">Returned if nothing is left of the name</param>
        public static string Sanitize(string? input, string? fallback = null)
        {
            fallback ??= Platform.AppContext.GetString(Resource.String.default_file_name);

            if (string.IsNullOrWhiteSpace(input))
            {
                return fallback;
            }

            var builder = new StringBuilder(input.Length);
            foreach (char character in input)
            {
                if (character == '/' || character == '\\')
                {
                    builder.Append('_');
                }
                else if (!char.IsControl(character) && Array.IndexOf(UnsafeFileNameChars, character) < 0)
                {
                    builder.Append(character);
                }
            }

            //Spaces, dots or dashes at the beginning/end. A leading dot would also hide the file
            string sanitized = builder.ToString().Trim('.', ' ', '-');

            //Windows also reserves them when followed by an extension, such as "NUL.txt"
            if (ReservedNames.Contains(sanitized.Split('.')[0].TrimEnd(' ')))
            {
                sanitized = $"_{sanitized}";
            }

            if (sanitized.Length > MaxLength)
            {
                //Do not cut a surrogate pair in half
                int length = char.IsHighSurrogate(sanitized[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
                sanitized = sanitized[..length].TrimEnd('.', ' ', '-');
            }

            return sanitized.Length == 0 ? fallback : sanitized;
        }

        /// <summary>
        /// Removes the extension from the name, if it ends with it. Only that extension is removed, so a dot elsewhere in the name is kept.
        /// </summary>
        /// <param name="name">The name, for example "Route.gpx"</param>
        /// <param name="extension">The extension including the dot, for example ".gpx"</param>
        public static string RemoveExtension(string? name, string extension)
        {
            if (string.IsNullOrEmpty(name))
            {
                return string.Empty;
            }

            return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name[..^extension.Length] : name;
        }
    }
}
