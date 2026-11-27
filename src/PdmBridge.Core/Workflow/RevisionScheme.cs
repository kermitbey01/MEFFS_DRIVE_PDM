using System;
using System.Globalization;

namespace PdmBridge.Core.Workflow
{
    public static class RevisionScheme
    {
        private const string AllowedLetters = "ABCDEFGHJKLMNPQRSTUVWXYZ"; // I and O skipped

        public static string NextRevision(string? currentRevision, string scheme = "numeric2")
        {
            if (string.Equals(scheme, "letters", StringComparison.OrdinalIgnoreCase))
                return NextLetterRevision(currentRevision);

            return NextNumeric2Revision(currentRevision);
        }

        public static string NextNumeric2Revision(string? current)
        {
            if (string.IsNullOrWhiteSpace(current) || current == "—" || current == "-")
                return "01";

            if (int.TryParse(current!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
            {
                int next = num + 1;
                return next < 100
                    ? next.ToString("D2", CultureInfo.InvariantCulture)
                    : next.ToString(CultureInfo.InvariantCulture);
            }

            return "01";
        }

        public static string NextLetterRevision(string? current)
        {
            if (string.IsNullOrWhiteSpace(current) || current == "—" || current == "-" || current == "00")
                return "A";

            var clean = current!.Trim().ToUpperInvariant();
            if (clean.Length == 1)
            {
                var idx = AllowedLetters.IndexOf(clean[0]);
                if (idx >= 0 && idx < AllowedLetters.Length - 1)
                    return AllowedLetters[idx + 1].ToString();
                if (idx == AllowedLetters.Length - 1)
                    return "AA";
            }

            return clean + "A";
        }
    }
}
