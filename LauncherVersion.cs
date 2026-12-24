using System;
using System.Text.RegularExpressions;

namespace n1ssan_launcher
{
    /// <summary>
    /// The workspace build version. Mirrors the VERSION file and the overlay's
    /// kOverlayVersion; release builds display the short tag in the title bar.
    /// </summary>
    internal static class LauncherVersion
    {
        public const string Full = "Beta.Build.v1.0.5";
        public const string Display = "v1.0.5";

        // Build marker for rebuilds published under the same version. The release
        // publishes the same number in n1ssan-build.json; a launcher offers the
        // update when the release marker is larger than this one.
        public const int Build = 4;

        public static readonly Version Number = new(1, 0, 5);

        private static readonly Regex Pattern = new(
            @"(\d+)\.(\d+)\.(\d+)",
            RegexOptions.Compiled);

        public static string ShortTag(Version version)
            => $"v{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";

        public static bool TryParse(string? text, out Version version)
        {
            version = new Version(0, 0, 0);

            if (string.IsNullOrWhiteSpace(text))
                return false;

            Match match = Pattern.Match(text);
            if (!match.Success)
                return false;

            if (!int.TryParse(match.Groups[1].Value, out int major) ||
                !int.TryParse(match.Groups[2].Value, out int minor) ||
                !int.TryParse(match.Groups[3].Value, out int patch))
            {
                return false;
            }

            version = new Version(major, minor, patch);
            return true;
        }
    }
}
