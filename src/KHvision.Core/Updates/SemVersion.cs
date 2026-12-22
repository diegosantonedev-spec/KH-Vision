using System.Globalization;

namespace KHvision.Core.Updates;

/// <summary>
/// Parser e comparatore conforme a SemVer 2.0.0.
/// Supporta prefisso opzionale 'v'/'V', segmenti di prerelease con confronto numerico
/// (es. 0.7.0-beta &lt; 0.7.0-beta.2 &lt; 0.7.0-beta.10 &lt; 0.7.0 &lt; 1.0.0) e build metadata (+meta, ignorati nel confronto).
/// </summary>
public sealed class SemVersion : IComparable<SemVersion>, IEquatable<SemVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string? PreRelease { get; }
    public string? BuildMetadata { get; }
    public IReadOnlyList<string> PreReleaseIdentifiers { get; }

    public bool IsPreRelease => PreReleaseIdentifiers.Count > 0;

    private SemVersion(
        int major,
        int minor,
        int patch,
        string? preRelease,
        IReadOnlyList<string> preReleaseIdentifiers,
        string? buildMetadata)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        PreRelease = preRelease;
        PreReleaseIdentifiers = preReleaseIdentifiers;
        BuildMetadata = buildMetadata;
    }

    public static SemVersion Parse(string input)
    {
        if (!TryParse(input, out SemVersion? version) || version is null)
        {
            throw new FormatException($"Versione SemVer non valida: '{input}'.");
        }

        return version;
    }

    public static bool TryParse(string? input, out SemVersion? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        ReadOnlySpan<char> span = input.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        if (span.IsEmpty)
        {
            return false;
        }

        string? buildMetadata = null;
        int plusIndex = span.IndexOf('+');
        if (plusIndex >= 0)
        {
            ReadOnlySpan<char> metaSpan = span[(plusIndex + 1)..];
            if (metaSpan.IsEmpty)
            {
                return false;
            }

            buildMetadata = metaSpan.ToString();
            span = span[..plusIndex];
        }

        string? preRelease = null;
        string[] preIdentifiers = [];
        int hyphenIndex = span.IndexOf('-');
        if (hyphenIndex >= 0)
        {
            ReadOnlySpan<char> preSpan = span[(hyphenIndex + 1)..];
            if (preSpan.IsEmpty)
            {
                return false;
            }

            preRelease = preSpan.ToString();
            preIdentifiers = preRelease.Split('.');
            foreach (string segment in preIdentifiers)
            {
                if (string.IsNullOrEmpty(segment) || !IsValidPreReleaseIdentifier(segment))
                {
                    return false;
                }
            }

            span = span[..hyphenIndex];
        }

        string[] coreParts = span.ToString().Split('.');
        if (coreParts.Length != 3)
        {
            return false;
        }

        if (!TryParseNonNegativeInt(coreParts[0], out int major) ||
            !TryParseNonNegativeInt(coreParts[1], out int minor) ||
            !TryParseNonNegativeInt(coreParts[2], out int patch))
        {
            return false;
        }

        result = new SemVersion(major, minor, patch, preRelease, preIdentifiers, buildMetadata);
        return true;
    }

    public int CompareTo(SemVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;

        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;

        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        // SemVer 2.0.0 §11.3: una versione stabile ha sempre precedenza superiore a una prerelease
        if (!IsPreRelease && !other.IsPreRelease) return 0;
        if (!IsPreRelease) return 1;
        if (!other.IsPreRelease) return -1;

        int minCount = Math.Min(PreReleaseIdentifiers.Count, other.PreReleaseIdentifiers.Count);
        for (int i = 0; i < minCount; i++)
        {
            int segCmp = ComparePreReleaseIdentifier(PreReleaseIdentifiers[i], other.PreReleaseIdentifiers[i]);
            if (segCmp != 0)
            {
                return segCmp;
            }
        }

        // SemVer 2.0.0 §11.4.4: un set più ampio di identificatori prerelease ha precedenza maggiore
        return PreReleaseIdentifiers.Count.CompareTo(other.PreReleaseIdentifiers.Count);
    }

    public bool Equals(SemVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is SemVersion other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Major);
        hash.Add(Minor);
        hash.Add(Patch);
        foreach (string id in PreReleaseIdentifiers)
        {
            if (IsAsciiDigits(id) && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong numeric))
            {
                hash.Add(numeric);
            }
            else
            {
                hash.Add(id, StringComparer.Ordinal);
            }
        }

        return hash.ToHashCode();
    }

    public override string ToString()
    {
        string core = string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
        return string.IsNullOrEmpty(PreRelease) ? core : $"{core}-{PreRelease}";
    }

    public static bool operator ==(SemVersion? left, SemVersion? right) =>
        ReferenceEquals(left, right) || (left is not null && left.Equals(right));

    public static bool operator !=(SemVersion? left, SemVersion? right) => !(left == right);

    public static bool operator <(SemVersion left, SemVersion right) => left.CompareTo(right) < 0;

    public static bool operator <=(SemVersion left, SemVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >(SemVersion left, SemVersion right) => left.CompareTo(right) > 0;

    public static bool operator >=(SemVersion left, SemVersion right) => left.CompareTo(right) >= 0;

    private static int ComparePreReleaseIdentifier(string a, string b)
    {
        bool aNumeric = IsAsciiDigits(a);
        bool bNumeric = IsAsciiDigits(b);

        if (aNumeric && bNumeric)
        {
            if (ulong.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out ulong aNum) &&
                ulong.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out ulong bNum))
            {
                return aNum.CompareTo(bNum);
            }

            // Fallback arbitrario per numeri enormi
            string aTrim = a.TrimStart('0');
            string bTrim = b.TrimStart('0');
            int lenCmp = aTrim.Length.CompareTo(bTrim.Length);
            return lenCmp != 0 ? lenCmp : string.CompareOrdinal(aTrim, bTrim);
        }

        // SemVer 2.0.0 §11.4.3: identificatori numerici hanno sempre precedenza inferiore ai non-numerici
        if (aNumeric) return -1;
        if (bNumeric) return 1;

        return string.CompareOrdinal(a, b);
    }

    private static bool TryParseNonNegativeInt(string part, out int value)
    {
        value = 0;
        if (string.IsNullOrEmpty(part) || !IsAsciiDigits(part))
        {
            return false;
        }

        return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsAsciiDigits(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return false;
        }

        foreach (char ch in s)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidPreReleaseIdentifier(string s)
    {
        foreach (char ch in s)
        {
            bool valid = (ch >= '0' && ch <= '9') ||
                         (ch >= 'A' && ch <= 'Z') ||
                         (ch >= 'a' && ch <= 'z') ||
                         ch == '-';
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }
}
