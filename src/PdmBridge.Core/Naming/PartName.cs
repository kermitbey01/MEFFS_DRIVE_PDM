using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PdmBridge.Core.Naming
{
    /// <summary>
    /// Parça adı: <c>[TAKIM]-[ALTSİSTEM]-[TÜR]-[NNN](-[YÖN])_[Açıklama]</c>, ör. <c>SU-FC-P-012-FL_UprightKnuckle</c>.
    /// Numara takım başına tek sayaçtır (alt sistem ve türden bağımsız); Master her takımda 000'dır.
    /// Açıklama İngilizce PascalCase, yalnızca A-Z a-z 0-9, en çok 30 karakter.
    /// </summary>
    public sealed class PartName
    {
        public const int MaxDescriptionLength = 30;
        public const int MasterNumber = 0;
        public const string MasterType = "M";

        private static readonly Regex Pattern = new Regex(
            @"^(?<team>[A-Z0-9]{1,4})-(?<sub>[A-Z0-9]{1,4})-(?<type>[A-Z0-9]{1,4})-(?<num>\d{3,4})(?:-(?<dir>[A-Z0-9]{1,4}))?_(?<desc>[A-Za-z0-9]{1,30})$");

        public string Team { get; set; } = string.Empty;
        public string Subsystem { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public int Number { get; set; }
        /// <summary>Boş olabilir.</summary>
        public string Direction { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;

        /// <summary>Uzantısız dosya adı.</summary>
        public string BaseName =>
            $"{Team}-{Subsystem}-{Type}-{Number.ToString("D3", CultureInfo.InvariantCulture)}" +
            (string.IsNullOrEmpty(Direction) ? string.Empty : "-" + Direction) + "_" + Description;

        public string FileName(string extension) => BaseName + "." + extension.TrimStart('.').ToUpperInvariant();

        /// <summary>Dosya adını (uzantılı ya da uzantısız) çözer; kurala uymuyorsa null.</summary>
        public static PartName? TryParse(string fileName)
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            var m = Pattern.Match(name);
            if (!m.Success)
                return null;
            return new PartName
            {
                Team = m.Groups["team"].Value,
                Subsystem = m.Groups["sub"].Value,
                Type = m.Groups["type"].Value,
                Number = int.Parse(m.Groups["num"].Value, CultureInfo.InvariantCulture),
                Direction = m.Groups["dir"].Success ? m.Groups["dir"].Value : string.Empty,
                Description = m.Groups["desc"].Value
            };
        }

        /// <summary>
        /// Yazılan açıklamayı kurala uydurur: Türkçe harfler İngilizce karşılığına, boşluk/tire/alt çizgiyle ayrılan
        /// kelimeler PascalCase'e çevrilir, diğer karakterler atılır, 30 karaktere kısaltılır. "ön braket" → "OnBraket".
        /// </summary>
        public static string CleanDescription(string? text)
        {
            var sb = new StringBuilder();
            bool upperNext = true;
            foreach (var ch0 in (text ?? string.Empty).Trim())
            {
                var ch = Transliterate(ch0);
                if (ch == '\0')
                {
                    upperNext = true; // ayırıcı: sonraki harf büyük
                    continue;
                }
                if (char.IsLetter(ch))
                {
                    sb.Append(upperNext ? char.ToUpperInvariant(ch) : ch);
                    upperNext = false;
                }
                else if (char.IsDigit(ch))
                {
                    sb.Append(ch);
                    upperNext = true;
                }
            }
            var s = sb.ToString();
            return s.Length > MaxDescriptionLength ? s.Substring(0, MaxDescriptionLength) : s;
        }

        private static char Transliterate(char c)
        {
            switch (c)
            {
                case 'ç': return 'c';
                case 'Ç': return 'C';
                case 'ğ': return 'g';
                case 'Ğ': return 'G';
                case 'ı': return 'i';
                case 'İ': return 'I';
                case 'ö': return 'o';
                case 'Ö': return 'O';
                case 'ş': return 's';
                case 'Ş': return 'S';
                case 'ü': return 'u';
                case 'Ü': return 'U';
            }
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                return c;
            return '\0';
        }

        /// <summary>Seçimlerin ve açıklamanın geçerliliği; sorun yoksa null, varsa kullanıcıya gösterilecek metin.</summary>
        public static string? Validate(NamingCatalog catalog, PartName n, string extension)
        {
            if (catalog.Team(n.Team) == null)
                return "Alt takım seçin.";
            if (catalog.Subsystem(n.Team, n.Subsystem) == null)
                return "Alt sistem seçin.";
            var type = catalog.Type(n.Type);
            if (type == null)
                return "Tür seçin.";
            if (!string.IsNullOrEmpty(type.Extension) && !string.IsNullOrEmpty(extension) &&
                !string.Equals(type.Extension.TrimStart('.'), extension.TrimStart('.'), StringComparison.OrdinalIgnoreCase))
                return $"{type.Code} türü {type.Extension} dosyası içindir; bu dosya {extension.TrimStart('.').ToUpperInvariant()}.";
            if (!string.IsNullOrEmpty(n.Direction) && catalog.Direction(n.Direction) == null)
                return "Yön belirteci listede yok.";
            if (string.IsNullOrEmpty(n.Description))
                return "Açıklama boş bırakılamaz.";
            if (n.Description.Length > MaxDescriptionLength)
                return $"Açıklama en fazla {MaxDescriptionLength} karakter olabilir.";
            if (!Regex.IsMatch(n.Description, "^[A-Za-z0-9]+$"))
                return "Açıklamada yalnızca harf (A-Z, Türkçe karakter olmadan) ve rakam olabilir.";
            if (string.Equals(n.Type, MasterType, StringComparison.OrdinalIgnoreCase) && n.Number != MasterNumber)
                return "Master'ın numarası 000 olmalı.";
            return null;
        }
    }
}
