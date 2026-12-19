using System.Globalization;

namespace RadioSignal.Remote
{
    /// <summary>
    /// Orders probe versions. The probe has a version of its own, <c>&lt;Version&gt;</c> in RadioSignalProbe.Host.csproj,
    /// bumped only when the probe changes:
    /// <list type="bullet">
    /// <item>a release is that version exactly: "1.4.0";</item>
    /// <item>a local build (build-probe-update.ps1 without -Release) is a pre-release of it, stamped with the UTC build
    /// time and commit: "1.4.0-dev.202612181530+abc1234". It sorts below 1.4.0, and above any older release, so bump the
    /// version when you start changing the probe and your local builds rank as newer than what's out.</item>
    /// <item>builds from before probe versions ("2026.1214.1530+e553d35", a date) sort below every numbered version.</item>
    /// </list>
    /// Build metadata (after "+") doesn't order, as in SemVer.
    /// </summary>
    public static class ProbeVersion
    {
        /// <summary>Below zero when <paramref name="a"/> is older than <paramref name="b"/>, zero when they rank alike, above when newer.</summary>
        public static int Compare(string? a, string? b)
        {
            var x = Parse(a);
            var y = Parse(b);
            if (x == null || y == null)
                return (x == null ? 0 : 1) - (y == null ? 0 : 1);   // an unreadable version is the oldest
            int c = x.Value.Legacy.CompareTo(y.Value.Legacy);
            if (c != 0)
                return -c;                                            // legacy (date) builds below numbered ones
            for (int i = 0; i < 3; i++)
            {
                c = x.Value.Numbers[i].CompareTo(y.Value.Numbers[i]);
                if (c != 0)
                    return c;
            }
            return ComparePreRelease(x.Value.PreRelease, y.Value.PreRelease);
        }

        /// <summary>True when <paramref name="candidate"/> is newer than <paramref name="installed"/>.</summary>
        public static bool IsNewer(string? candidate, string? installed) => Compare(candidate, installed) > 0;

        /// <summary>The version without its build metadata ("1.4.0-dev.202612181530+abc1234" → "1.4.0-dev.202612181530"), for showing.</summary>
        public static string Short(string version)
        {
            int plus = version.IndexOf('+');
            return plus > 0 ? version[..plus] : version;
        }

        private readonly record struct Parsed(bool Legacy, long[] Numbers, string[] PreRelease);

        private static Parsed? Parse(string? version)
        {
            if (string.IsNullOrWhiteSpace(version))
                return null;
            string core = version.Trim();
            int plus = core.IndexOf('+');
            if (plus >= 0)
                core = core[..plus];
            string[] pre = [];
            int dash = core.IndexOf('-');
            if (dash >= 0)
            {
                pre = core[(dash + 1)..].Split('.');
                core = core[..dash];
            }
            string[] parts = core.Split('.');
            if (parts.Length is < 1 or > 4)
                return null;
            var numbers = new long[3];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out long n))
                    return null;
                if (i < 3)
                    numbers[i] = n;
            }
            // The date-stamped builds before probe versions: yyyy.MMdd.HHmm
            bool legacy = numbers[0] >= 2000;
            return new Parsed(legacy, numbers, pre);
        }

        // SemVer 2.0 §11: a release ranks above its pre-releases; identifiers compare one by one, numbers numerically and
        // below text, and a longer list ranks above its prefix.
        private static int ComparePreRelease(string[] a, string[] b)
        {
            if (a.Length == 0 || b.Length == 0)
                return (a.Length == 0 ? 1 : 0) - (b.Length == 0 ? 1 : 0);
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                bool an = long.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out long na);
                bool bn = long.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out long nb);
                int c = an && bn ? na.CompareTo(nb)
                    : an ? -1
                    : bn ? 1
                    : string.CompareOrdinal(a[i], b[i]);
                if (c != 0)
                    return c;
            }
            return a.Length.CompareTo(b.Length);
        }
    }
}
