using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PdmBridge.Core.Naming
{
    /// <summary>
    /// İsimlendirme şablonunu (xlsx; Google Sheet de xlsx olarak indirilir) okur. Sayfalar adlarıyla, sütunlar başlıklarıyla
    /// bulunur; sıraları değişse de çalışır. Okunan sayfalar: "Takımlar", "Alt Sistemler", "Türler", "Yönler".
    /// </summary>
    public static class NamingCatalogXlsx
    {
        public const string DirectionsSheet = "Yönler";
        private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace PR = "http://schemas.openxmlformats.org/package/2006/relationships";
        private static readonly XNamespace CT = "http://schemas.openxmlformats.org/package/2006/content-types";
        private static readonly Regex CodePattern = new Regex("^[A-Z0-9]{1,4}$");

        public static NamingCatalog Parse(Stream xlsx)
        {
            using var zip = new ZipArchive(xlsx, ZipArchiveMode.Read, leaveOpen: true);
            var sheets = ReadSheets(zip);
            var catalog = new NamingCatalog();

            foreach (var row in Rows(sheets, "Takımlar"))
            {
                var code = Get(row, "Kod");
                if (!IsCode(code))
                    continue;
                catalog.Teams.Add(new NamingOption
                {
                    Code = code,
                    Description = Join(Get(row, "Ad (EN)"), Get(row, "Ad (TR)")),
                    Folder = Get(row, "Klasör adı"),
                    Details = Get(row, "Not")
                });
            }
            foreach (var row in Rows(sheets, "Alt Sistemler"))
            {
                var team = Get(row, "Takım");
                var code = Get(row, "Kod");
                if (!IsCode(team) || !IsCode(code))
                    continue;
                catalog.Subsystems.Add(new NamingOption
                {
                    Team = team,
                    Code = code,
                    Description = Join(Get(row, "Ad (EN)"), Get(row, "Ad (TR)")),
                    Details = Get(row, "Kapsam")
                });
            }
            foreach (var row in Rows(sheets, "Türler"))
            {
                var code = Get(row, "Kod");
                if (!IsCode(code))
                    continue;
                catalog.Types.Add(new NamingOption
                {
                    Code = code,
                    Description = Get(row, "Ad (TR)"),
                    Extension = Get(row, "SolidWorks uzantısı").TrimStart('.').ToUpperInvariant(),
                    Folder = Get(row, "Klasör"),
                    Details = Get(row, "Açıklama")
                });
            }
            foreach (var row in Rows(sheets, DirectionsSheet))
            {
                var code = Get(row, "Kod");
                if (!IsCode(code))
                    continue;
                catalog.Directions.Add(new NamingOption { Code = code, Description = Get(row, "Açıklama") });
            }
            if (!sheets.ContainsKey(Key(DirectionsSheet)))
                catalog.Directions = NamingCatalog.DefaultDirections();
            return catalog;
        }

        /// <summary>
        /// Şablonda "Yönler" sayfası yoksa varsayılan yön belirteçleriyle ekler (diğer sayfalara dokunmaz). Varsa aynısını döner.
        /// </summary>
        public static byte[] EnsureDirectionsSheet(byte[] xlsx)
        {
            using var ms = new MemoryStream();
            ms.Write(xlsx, 0, xlsx.Length);
            ms.Position = 0;
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
            {
                var wbEntry = zip.GetEntry("xl/workbook.xml") ?? throw new InvalidDataException("workbook.xml yok");
                var relsEntry = zip.GetEntry("xl/_rels/workbook.xml.rels") ?? throw new InvalidDataException("workbook.xml.rels yok");
                var ctEntry = zip.GetEntry("[Content_Types].xml") ?? throw new InvalidDataException("[Content_Types].xml yok");
                var wb = Load(wbEntry);
                var sheetsEl = wb.Root!.Element(S + "sheets")!;
                if (sheetsEl.Elements(S + "sheet").Any(e => Key((string?)e.Attribute("name") ?? string.Empty) == Key(DirectionsSheet)))
                    return xlsx;

                var rels = Load(relsEntry);
                var ct = Load(ctEntry);
                int n = 1;
                while (zip.GetEntry($"xl/worksheets/sheet{n}.xml") != null)
                    n++;
                var relId = "rIdPdmDir" + n;
                int sheetId = sheetsEl.Elements(S + "sheet").Select(e => (int?)e.Attribute("sheetId") ?? 0).DefaultIfEmpty(0).Max() + 1;

                sheetsEl.Add(new XElement(S + "sheet", new XAttribute("name", DirectionsSheet), new XAttribute("sheetId", sheetId),
                    new XAttribute(R + "id", relId)));
                rels.Root!.Add(new XElement(PR + "Relationship", new XAttribute("Id", relId),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                    new XAttribute("Target", $"worksheets/sheet{n}.xml")));
                ct.Root!.Add(new XElement(CT + "Override", new XAttribute("PartName", $"/xl/worksheets/sheet{n}.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")));

                var rows = new List<string[]> { new[] { "Kod", "Açıklama" } };
                rows.AddRange(NamingCatalog.DefaultDirections().Select(d => new[] { d.Code, d.Description }));
                var sheetData = new XElement(S + "sheetData", rows.Select((r, i) => new XElement(S + "row", new XAttribute("r", i + 1),
                    r.Select((v, c) => new XElement(S + "c", new XAttribute("r", $"{(char)('A' + c)}{i + 1}"), new XAttribute("t", "inlineStr"),
                        new XElement(S + "is", new XElement(S + "t", v)))))));
                var sheetXml = new XDocument(new XElement(S + "worksheet",
                    new XElement(S + "cols",
                        new XElement(S + "col", new XAttribute("min", 1), new XAttribute("max", 1), new XAttribute("width", 10), new XAttribute("customWidth", 1)),
                        new XElement(S + "col", new XAttribute("min", 2), new XAttribute("max", 2), new XAttribute("width", 40), new XAttribute("customWidth", 1))),
                    sheetData));

                Save(wbEntry, wb);
                Save(relsEntry, rels);
                Save(ctEntry, ct);
                var newEntry = zip.CreateEntry($"xl/worksheets/sheet{n}.xml");
                using (var s = newEntry.Open())
                    sheetXml.Save(s);
            }
            return ms.ToArray();
        }

        // ───────────────────────── okuma yardımcıları ─────────────────────────

        private static Dictionary<string, List<string[]>> ReadSheets(ZipArchive zip)
        {
            var shared = new List<string>();
            var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
            if (ssEntry != null)
            {
                foreach (var si in Load(ssEntry).Root!.Elements(S + "si"))
                    shared.Add(string.Concat(si.Descendants(S + "t").Select(t => t.Value)));
            }

            var wb = Load(zip.GetEntry("xl/workbook.xml") ?? throw new InvalidDataException("Geçerli bir xlsx değil (workbook.xml yok)."));
            var relsEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
            var targets = relsEntry == null
                ? new Dictionary<string, string>()
                : Load(relsEntry).Root!.Elements(PR + "Relationship")
                    .ToDictionary(e => (string)e.Attribute("Id")!, e => (string)e.Attribute("Target")!);

            var result = new Dictionary<string, List<string[]>>();
            foreach (var sheet in wb.Root!.Element(S + "sheets")?.Elements(S + "sheet") ?? Enumerable.Empty<XElement>())
            {
                var name = (string?)sheet.Attribute("name") ?? string.Empty;
                var rid = (string?)sheet.Attribute(R + "id") ?? string.Empty;
                if (!targets.TryGetValue(rid, out var target))
                    continue;
                target = target.TrimStart('/');
                var path = target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase) ? target : "xl/" + target;
                var entry = zip.GetEntry(path);
                if (entry == null)
                    continue;
                result[Key(name)] = ReadRows(Load(entry), shared);
            }
            return result;
        }

        private static List<string[]> ReadRows(XDocument sheet, List<string> shared)
        {
            var rows = new List<string[]>();
            foreach (var row in sheet.Descendants(S + "row"))
            {
                var cells = new SortedDictionary<int, string>();
                foreach (var c in row.Elements(S + "c"))
                {
                    var col = ColumnIndex((string?)c.Attribute("r") ?? string.Empty);
                    if (col < 0)
                        continue;
                    var type = (string?)c.Attribute("t");
                    string value;
                    if (type == "s")
                        value = int.TryParse(c.Element(S + "v")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i < shared.Count ? shared[i] : string.Empty;
                    else if (type == "inlineStr")
                        value = string.Concat(c.Descendants(S + "t").Select(t => t.Value));
                    else
                        value = c.Element(S + "v")?.Value ?? string.Empty;
                    cells[col] = value.Trim();
                }
                if (cells.Count == 0)
                    continue;
                var arr = new string[cells.Keys.Max() + 1];
                for (int k = 0; k < arr.Length; k++)
                    arr[k] = cells.TryGetValue(k, out var v) ? v : string.Empty;
                rows.Add(arr);
            }
            return rows;
        }

        /// <summary>Sayfanın satırları: ilk satır başlık; başlık → değer sözlüğü olarak.</summary>
        private static IEnumerable<Dictionary<string, string>> Rows(Dictionary<string, List<string[]>> sheets, string name)
        {
            if (!sheets.TryGetValue(Key(name), out var rows) || rows.Count < 2)
                yield break;
            var header = rows[0].Select(Key).ToArray();
            foreach (var r in rows.Skip(1))
            {
                var d = new Dictionary<string, string>();
                for (int i = 0; i < header.Length && i < r.Length; i++)
                    if (!string.IsNullOrEmpty(header[i]) && !d.ContainsKey(header[i]))
                        d[header[i]] = r[i];
                yield return d;
            }
        }

        /// <summary>Başlığa göre değer; başlık "Klasör" gibi kısaltılmış verilirse onunla başlayan ilk sütun.</summary>
        private static string Get(Dictionary<string, string> row, string header)
        {
            var k = Key(header);
            if (row.TryGetValue(k, out var v))
                return v;
            return row.FirstOrDefault(kv => kv.Key.StartsWith(k, StringComparison.Ordinal)).Value ?? string.Empty;
        }

        private static bool IsCode(string s) => CodePattern.IsMatch(s ?? string.Empty);

        private static string Join(string en, string tr) =>
            string.IsNullOrEmpty(en) ? tr : string.IsNullOrEmpty(tr) || string.Equals(en, tr, StringComparison.OrdinalIgnoreCase) ? en : $"{en} – {tr}";

        /// <summary>Karşılaştırma anahtarı: Türkçe büyük/küçük harf farkı ve boşluklar önemsiz.</summary>
        private static string Key(string s) =>
            (s ?? string.Empty).Trim().ToLower(new CultureInfo("tr-TR")).Replace("  ", " ");

        private static int ColumnIndex(string cellRef)
        {
            int col = 0, i = 0;
            for (; i < cellRef.Length && char.IsLetter(cellRef[i]); i++)
                col = col * 26 + (char.ToUpperInvariant(cellRef[i]) - 'A' + 1);
            return i == 0 ? -1 : col - 1;
        }

        private static XDocument Load(ZipArchiveEntry e)
        {
            using var s = e.Open();
            return XDocument.Load(s);
        }

        private static void Save(ZipArchiveEntry e, XDocument doc)
        {
            using var s = e.Open();
            s.SetLength(0);
            doc.Save(s);
        }
    }
}
