using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Tasarım brief'i (PDF, A4): teknik resim antedine benzeyen başlık bloğu, önizleme + özellik tablosu, uyarılar ve sıkışık
    /// tablolar (teknik resimler, parça listesi / kullanıldığı montajlar, notlar, sürüm geçmişi, paket içeriği).
    /// </summary>
    internal static class BriefPdf
    {
        private const double PageW = 595.28, PageH = 841.89, M = 28, Bottom = PageH - 34;
        private const string Sans = "Segoe UI", Mono = "Consolas";

        private static readonly XColor Ink = XColor.FromArgb(30, 34, 40);
        private static readonly XColor Muted = XColor.FromArgb(110, 116, 124);
        private static readonly XColor Rule = XColor.FromArgb(170, 176, 184);
        private static readonly XColor Band = XColor.FromArgb(232, 236, 241);
        private static readonly XColor Accent = XColor.FromArgb(28, 78, 140);
        private static readonly XColor Warn = XColor.FromArgb(150, 80, 0);
        private static readonly XColor WarnBack = XColor.FromArgb(255, 244, 214);

        private static bool _fontsConfigured;

        public static byte[] Render(BriefData d)
        {
            if (!_fontsConfigured)
            {
                // PDFsharp: Windows yazı tipleri dosyadan okunup PDF'e gömülür (Türkçe karakterler için).
                try { GlobalFontSettings.FontResolver = new WindowsFontResolver(); } catch (InvalidOperationException) { }
                _fontsConfigured = true;
            }

            var doc = new PdfDocument();
            doc.Info.Title = $"Tasarım Brief — {d.FileName}";
            doc.Info.Author = d.PreparedBy;
            doc.Info.Creator = "PDM Drive Bridge";
            var r = new Writer(doc, d);
            r.Draw();
            r.Finish();
            using (var ms = new MemoryStream())
            {
                doc.Save(ms, false);
                return ms.ToArray();
            }
        }

        /// <summary>Segoe UI ve Consolas'ı (normal / kalın) Windows yazı tipi klasöründen verir.</summary>
        private sealed class WindowsFontResolver : IFontResolver
        {
            private static readonly string FontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);

            public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic)
            {
                bool mono = familyName.StartsWith("Consolas", StringComparison.OrdinalIgnoreCase);
                var face = mono ? (isBold ? "consolab.ttf" : "consola.ttf") : (isBold ? "segoeuib.ttf" : "segoeui.ttf");
                return new FontResolverInfo(face);
            }

            public byte[] GetFont(string faceName) => File.ReadAllBytes(Path.Combine(FontsDir, faceName));
        }

        private sealed class Writer
        {
            private readonly PdfDocument _doc;
            private readonly BriefData _d;
            private readonly List<PdfPage> _pages = new List<PdfPage>();
            private readonly List<MemoryStream> _imageStreams = new List<MemoryStream>();
            private XGraphics _g = null!;
            private double _y;

            private readonly XFont _f7 = new XFont(Sans, 7);
            private readonly XFont _f75 = new XFont(Sans, 7.5);
            private readonly XFont _f75b = new XFont(Sans, 7.5, XFontStyleEx.Bold);
            private readonly XFont _f6 = new XFont(Sans, 6);
            private readonly XFont _f6b = new XFont(Sans, 6, XFontStyleEx.Bold);
            private readonly XFont _f8b = new XFont(Sans, 8, XFontStyleEx.Bold);
            private readonly XFont _title = new XFont(Sans, 16, XFontStyleEx.Bold);
            private readonly XFont _mono = new XFont(Mono, 7.5);
            private readonly XFont _monoB = new XFont(Mono, 9, XFontStyleEx.Bold);

            public Writer(PdfDocument doc, BriefData d)
            {
                _doc = doc;
                _d = d;
                _logo = LoadLogo();
                NewPage();
            }

            private void NewPage()
            {
                _g?.Dispose();
                var page = _doc.AddPage();
                page.Width = XUnit.FromPoint(PageW);
                page.Height = XUnit.FromPoint(PageH);
                _pages.Add(page);
                _g = XGraphics.FromPdfPage(page);
                _y = M;
                if (_pages.Count > 1)
                {
                    // Devam sayfası: ince başlık.
                    if (_logo != null)
                        DrawImageFit(_logo, PageW - M - 34, _y - 6, 34, 18);
                    Text($"{_d.FileName}  ·  Rev {_d.Revision} · v{_d.Version}  ·  TASARIM BRIEF (devam)", _f7, Muted, M, _y);
                    _y += 12;
                    Line(M, _y, PageW - M, _y, Rule, 0.5);
                    _y += 8;
                }
            }

            private void Ensure(double h)
            {
                if (_y + h > Bottom)
                    NewPage();
            }

            public void Draw()
            {
                TitleBlock();
                PreviewAndProperties();
                Warnings();
                DrawingsTable();
                if (_d.IsAssembly && _d.Bom.Count > 0)
                    BomTable();
                if (_d.UsedIn.Count > 0)
                    UsedInTable();
                NotesTable();
                VersionsTable();
                if (_d.Contents.Count > 0)
                    ContentsTable(); // yalnızca üretim paketinde (tek başına brief'in paketi yok)
                foreach (var sheet in _d.DrawingSheets)
                    DrawingPage(sheet);
            }

            /// <summary>Son: her sayfaya alt bilgi ve sayfa numarası.</summary>
            public void Finish()
            {
                _g.Dispose();
                for (int i = 0; i < _pages.Count; i++)
                {
                    using (var g = XGraphics.FromPdfPage(_pages[i], XGraphicsPdfPageOptions.Append))
                    {
                        // Resim sayfaları yatay: alt bilgi sayfanın kendi boyutuna göre.
                        double pw = _pages[i].Width.Point, ph = _pages[i].Height.Point;
                        double y = ph - 26;
                        g.DrawLine(new XPen(Rule, 0.5), M, y, pw - M, y);
                        g.DrawString($"PDM Drive Bridge · otomatik oluşturuldu {_d.PreparedAt:dd.MM.yyyy HH:mm} · {_d.PreparedBy} · " +
                                     $"değerler kasadaki v{_d.Version} kaydından", _f6, new XSolidBrush(Muted), new XPoint(M, y + 9));
                        var p = $"SAYFA {i + 1}/{_pages.Count}";
                        g.DrawString(p, _f6b, new XSolidBrush(Muted), new XPoint(pw - M - g.MeasureString(p, _f6b).Width, y + 9));
                    }
                }
                foreach (var s in _imageStreams)
                    s.Dispose();
            }

            // ── Başlık bloğu (teknik resim anteti gibi) ──
            private void TitleBlock()
            {
                double x = M, w = PageW - 2 * M, h = 62, right = 230;
                var pen = new XPen(Ink, 0.8);
                _g.DrawRectangle(pen, x, _y, w, h);
                _g.DrawLine(pen, x + w - right, _y, x + w - right, _y + h);

                // Sol köşe: takım logosu; yazılar onun sağından başlar.
                double logoW = 0;
                if (_logo != null)
                {
                    logoW = 64;
                    DrawImageFit(_logo, x + 6, _y + 5, logoW - 4, h - 10);
                    _g.DrawLine(new XPen(Rule, 0.5), x + logoW + 4, _y + 6, x + logoW + 4, _y + h - 6);
                    logoW += 6;
                }
                double tx = x + 8 + logoW, textW = w - right - 16 - logoW;
                Text(_d.IsPackage ? "TASARIM BRIEF'İ  ·  ÜRETİM PAKETİ" : "TASARIM BRIEF'İ", _f6b, Accent, tx, _y + 7);
                Text(Fit(Path.GetFileNameWithoutExtension(_d.FileName), _title, textW), _title, Ink, tx, _y + 17);
                Text(Fit($"{_d.KindText}  ·  {_d.RelativePath}", _f7, textW), _f7, Muted, tx, _y + 44);

                // Sağ: 3 x 2 hücre.
                double cx = x + w - right, cw = right / 3.0, ch = h / 2.0;
                var cells = new[]
                {
                    ("REVİZYON", _d.Revision), ("SÜRÜM", "v" + _d.Version), ("DURUM", _d.State),
                    ("ALT TAKIM", _d.Subteam), ("SEZON", _d.Season), ("TARİH", _d.PreparedAt.ToString("dd.MM.yyyy"))
                };
                for (int i = 0; i < cells.Length; i++)
                {
                    double cellX = cx + (i % 3) * cw, cellY = _y + (i / 3) * ch;
                    _g.DrawRectangle(new XPen(Ink, 0.5), cellX, cellY, cw, ch);
                    Text(cells[i].Item1, _f6, Muted, cellX + 4, cellY + 3);
                    var valueColor = i == 2 ? (_d.Approved ? XColor.FromArgb(25, 110, 45) : Warn) : Ink;
                    Text(Fit(cells[i].Item2, _monoB, cw - 8), _monoB, valueColor, cellX + 4, cellY + 13);
                }
                _y += h + 10;
            }

            // ── Önizleme + özellikler ──
            private void PreviewAndProperties()
            {
                double boxW = 190, boxH = 150, x = M;
                _g.DrawRectangle(new XPen(Rule, 0.6), XBrushes.White, x, _y, boxW, boxH);
                if (_d.Preview != null)
                {
                    var ms = new MemoryStream();
                    _d.Preview.Save(ms, ImageFormat.Png);
                    ms.Position = 0;
                    _imageStreams.Add(ms);
                    var img = XImage.FromStream(ms);
                    double scale = Math.Min((boxW - 10) / img.PointWidth, (boxH - 10) / img.PointHeight);
                    double iw = img.PointWidth * scale, ih = img.PointHeight * scale;
                    _g.DrawImage(img, x + (boxW - iw) / 2, _y + (boxH - ih) / 2, iw, ih);
                }
                else
                {
                    TextCentered("önizleme yok", _f7, Muted, x, _y + boxH / 2 - 4, boxW);
                }
                Text("ÖNİZLEME", _f6, Muted, x + 4, _y + 3);

                var p = _d.Physical;
                var rows = new List<(string, string)>
                {
                    ("Dosya", _d.FileName),
                    ("Açıklama", _d.Description.Length > 0 ? _d.Description.Replace('\n', ' ') : "—"),
                    ("Tür", _d.KindText),
                    ("Durum", _d.State + (_d.Approved && !string.IsNullOrEmpty(_d.ApprovedBy)
                        ? $" — {_d.ApprovedBy}{(_d.ApprovedAt.HasValue ? $", {_d.ApprovedAt:dd.MM.yyyy}" : string.Empty)}" : string.Empty)),
                    ("Revizyon / Sürüm", $"Rev {_d.Revision} · v{_d.Version}"),
                    ("Son check-in", (_d.LastCheckInBy.Length > 0 ? _d.LastCheckInBy : "—") +
                                     (_d.LastCheckInAt.HasValue ? $" · {_d.LastCheckInAt:dd.MM.yyyy HH:mm}" : string.Empty)),
                };
                if (_d.IsPart)
                {
                    rows.Add(("Malzeme", p?.HasMaterial == true ? p.Material : "— (atanmamış)"));
                    rows.Add(("Kütle", p?.MassKg is double kg ? PdmBridge.Core.Models.PartPhysicalProperties.FormatMass(kg) : "—"));
                    rows.Add(("Ölçüler (sınır kutusu)", p?.HasSize == true ? p.SizeText : "—"));
                    rows.Add(("Konfigürasyon", string.IsNullOrEmpty(p?.Configuration) ? "—" : p!.Configuration));
                }
                if (_d.IsAssembly)
                    rows.Add(("Parça çeşidi", _d.Bom.Count.ToString(CultureInfo.InvariantCulture)));
                rows.Add(("Toplam ihtiyaç", _d.TotalNeed.Length > 0 ? _d.TotalNeed : "—"));
                rows.Add(("Teknik resim", _d.Drawings.Count == 0 ? "yok" : _d.Drawings.Count.ToString(CultureInfo.InvariantCulture)));

                double tx = x + boxW + 10, tw = PageW - M - tx, rowH = 13.6, labelW = 92;
                double y = _y;
                foreach (var (k, v) in rows)
                {
                    Text(k.ToUpper(new CultureInfo("tr-TR")), _f6, Muted, tx, y + 3.5);
                    bool numeric = k == "Kütle" || k.StartsWith("Ölçüler") || k == "Revizyon / Sürüm";
                    var font = numeric ? _mono : _f75;
                    Text(Fit(v, font, tw - labelW - 2), font, Ink, tx + labelW, y + 2.5);
                    Line(tx, y + rowH, tx + tw, y + rowH, Rule, 0.35);
                    y += rowH;
                }
                Line(tx, _y, tx + tw, _y, Ink, 0.6);
                _y = Math.Max(_y + boxH, y) + 10;
            }

            private void Warnings()
            {
                if (_d.Warnings.Count == 0)
                    return;
                var lines = _d.Warnings.SelectMany(w => Wrap("• " + w, _f7, PageW - 2 * M - 12)).ToList(); // ⚠ Segoe UI'da yok
                double h = 8 + lines.Count * 9.5;
                Ensure(h + 8);
                _g.DrawRectangle(new XPen(XColor.FromArgb(220, 170, 60), 0.6), new XSolidBrush(WarnBack), M, _y, PageW - 2 * M, h);
                double y = _y + 4;
                foreach (var l in lines)
                {
                    Text(l, _f7, Warn, M + 6, y);
                    y += 9.5;
                }
                _y += h + 10;
            }

            private void DrawingsTable()
            {
                Section("Teknik resimler");
                if (_d.Drawings.Count == 0)
                {
                    Empty("Teknik resim yok.");
                    return;
                }
                Table(new[] { "RESİM", "SÜRÜM (model.resim)", "DURUM", "MODELE GÖRE" }, new[] { 0.30, 0.18, 0.20, 0.32 },
                    _d.Drawings.Select(x => new[] { x.Name, x.Label, x.State, x.Freshness }),
                    (row, col) => col == 3 && _d.Drawings[row].Stale ? Warn : (XColor?)null, monoCols: new[] { 1 });
                if (_d.DrawingSheets.Count > 0)
                {
                    _y -= 4;
                    Text(Fit((_d.DrawingSheets.Any(s => s.Pdf != null)
                            ? "Resimler brief'in son sayfalarında, A4'e sığdırılmış (SOLIDWORKS vektör çıktısı; yatay resimler 90° çevrilir)."
                            : $"Resimlerin görüntüleri brief'in son {_d.DrawingSheets.Count} sayfasında, A4'e sığdırılmış.") +
                            " Sadece önizleme içindir; üretimde orijinal çizimler kullanılmalı.", _f6, PageW - 2 * M - 4),
                        _f6, Muted, M + 2, _y);
                    _y += 12;
                }
            }

            private void BomTable()
            {
                Section($"Parça listesi ({_d.Bom.Count})");
                Table(new[] { "#", "PARÇA / ALT MONTAJ", "ADET", "MALZEME", "KÜTLE", "REV", "DURUM" },
                    new[] { 0.05, 0.33, 0.07, 0.20, 0.11, 0.07, 0.17 },
                    _d.Bom.Select((b, i) => new[] { (i + 1).ToString(), b.Name, b.Quantity, b.Material, b.Mass, b.Revision, b.State }),
                    (row, col) => col == 6 && _d.Bom[row].State != "Onaylandı" ? Warn : (XColor?)null, monoCols: new[] { 0, 2, 4, 5 });
            }

            private void UsedInTable()
            {
                Section("Kullanıldığı montajlar");
                Table(new[] { "MONTAJ", "ADET" }, new[] { 0.85, 0.15 }, _d.UsedIn.Select(u => new[] { u.Name, u.Quantity }), null, monoCols: new[] { 1 });
            }

            private void NotesTable()
            {
                Section("Notlar");
                if (_d.Notes.Count == 0)
                {
                    Empty("Not yok.");
                    return;
                }
                Table(new[] { "TARİH", "TÜR", "YAZAN", "NOT" }, new[] { 0.14, 0.11, 0.15, 0.60 },
                    _d.Notes.Select(n => new[] { n.When.ToString("dd.MM.yy HH:mm"), n.Kind, n.Who, n.Text }), null, wrapCol: 3);
            }

            private void VersionsTable()
            {
                Section("Sürüm geçmişi (son 6)");
                Table(new[] { "SÜRÜM", "TARİH", "KİM", "NOT" }, new[] { 0.12, 0.15, 0.20, 0.53 },
                    _d.Versions.Select(v => new[] { $"v{v.Version} R{v.Revision}", v.When.ToString("dd.MM.yy HH:mm"), v.Who, v.Note }),
                    null, monoCols: new[] { 0 }, wrapCol: 3);
            }

            private void ContentsTable()
            {
                Section("Paket içeriği");
                Table(new[] { "DOSYA", "BOYUT" }, new[] { 0.82, 0.18 },
                    _d.Contents.Select(c => new[] { c.Path, c.Size > 0 ? SizeText(c.Size) : "(bu belge)" }), null, monoCols: new[] { 1 });
            }

            // ── Takım logosu ve resim sayfaları ──
            private XImage? _logo;

            /// <summary>Uygulamaya gömülü takım logosu (Resources/team-logo.png); bulunamazsa logosuz devam edilir.</summary>
            private XImage? LoadLogo()
            {
                try
                {
                    var s = typeof(BriefPdf).Assembly.GetManifestResourceStream("PdmBridge.Agent.team-logo.png");
                    if (s == null)
                        return null;
                    var ms = new MemoryStream();
                    using (s)
                        s.CopyTo(ms);
                    ms.Position = 0;
                    _imageStreams.Add(ms); // PDF kaydedilene kadar açık kalmalı
                    return XImage.FromStream(ms);
                }
                catch (Exception)
                {
                    return null;
                }
            }

            /// <summary>Görüntüyü oranını koruyarak kutunun ortasına sığdırır.</summary>
            private void DrawImageFit(XImage img, double x, double y, double w, double h)
            {
                double scale = Math.Min(w / img.PointWidth, h / img.PointHeight);
                double iw = img.PointWidth * scale, ih = img.PointHeight * scale;
                _g.DrawImage(img, x + (w - iw) / 2, y + (h - ih) / 2, iw, ih);
            }


            /// <summary>
            /// Teknik resim sayfaları: her resim sayfası A4 dikey bir sayfaya, takım çerçevesi ve bilgi şeridiyle konur.
            /// SOLIDWORKS'ün vektör PDF'i varsa o (yüksek çözünürlük, yakınlaştırınca bulanıklaşmaz), yoksa önizleme görüntüsü.
            /// Resim 90° çevrilince daha büyük sığıyorsa (yatay kağıt) tamamı açıklamalarıyla birlikte çevrilir; çerçeve ve
            /// şerit değişmez.
            /// </summary>
            private void DrawingPage(DrawingSheet sheet)
            {
                if (sheet.Pdf != null)
                {
                    XPdfForm? form = null;
                    try
                    {
                        var ms = new MemoryStream(sheet.Pdf);
                        _imageStreams.Add(ms); // PDF kaydedilene kadar açık kalmalı
                        form = XPdfForm.FromStream(ms);
                    }
                    catch (Exception ex)
                    {
                        PdmBridge.Core.Diagnostics.PdmLog.Warn($"Resim PDF'i okunamadı, önizleme kullanılacak: {sheet.Name}", ex);
                    }
                    if (form != null)
                    {
                        int count = Math.Max(1, form.PageCount);
                        for (int i = 1; i <= count; i++)
                        {
                            form.PageNumber = i;
                            SheetPage(sheet, form, i, count);
                        }
                        return;
                    }
                }

                XImage? img = null;
                if (sheet.Image != null)
                {
                    var ms = new MemoryStream();
                    sheet.Image.Save(ms, ImageFormat.Png);
                    ms.Position = 0;
                    _imageStreams.Add(ms);
                    img = XImage.FromStream(ms);
                }
                SheetPage(sheet, img, 1, 1);
            }

            private const double NoteH = 14;

            /// <summary>Bir resim sayfası (A4 dikey). drawing null ise "önizleme alınamadı" yazar.</summary>
            private void SheetPage(DrawingSheet sheet, XImage? drawing, int pageNo, int pageCount)
            {
                _g.Dispose();
                var page = _doc.AddPage();
                double pw = PageW, ph = PageH;
                page.Width = XUnit.FromPoint(pw);
                page.Height = XUnit.FromPoint(ph);
                _pages.Add(page);
                _g = XGraphics.FromPdfPage(page);

                // Takım çerçevesi: sayfa kenarından 10 pt içeride ince çift çizgi.
                const double edge = 10, stripH = 30, footer = 30;
                _g.DrawRectangle(new XPen(Ink, 1.0), edge, edge, pw - 2 * edge, ph - 2 * edge);
                _g.DrawRectangle(new XPen(Rule, 0.4), edge + 2.5, edge + 2.5, pw - 2 * edge - 5, ph - 2 * edge - 5);

                // Resim alanı ve yerleşim (şeritteki ölçek için önce hesaplanır).
                double sx = edge + 6, sy = edge + 6, sw = pw - 2 * edge - 12;
                double ax = sx, ay = sy + stripH + 4, aw = sw, ah = ph - ay - footer - edge - NoteH;
                double nw = drawing?.PointWidth ?? 1, nh = drawing?.PointHeight ?? 1;
                double straight = Math.Min(aw / nw, ah / nh);
                double turned = Math.Min(aw / nh, ah / nw);
                bool rotate = drawing != null && turned > straight * 1.02;
                double scale = rotate ? turned : straight;

                // Bilgi şeridi: solda logo + ad, sağda bilgi hücreleri.
                _g.DrawRectangle(new XPen(Ink, 0.6), XBrushes.White, sx, sy, sw, stripH);
                double tx = sx + 6;
                if (_logo != null)
                {
                    DrawImageFit(_logo, sx + 3, sy + 3, 36, stripH - 6);
                    tx = sx + 44;
                }
                const double titleW = 128;
                Text("TEKNİK RESİM" + (pageCount > 1 ? $" · {pageNo}/{pageCount}" : string.Empty), _f6b, Accent, tx, sy + 4);
                Text(Fit(sheet.Name, _f8b, titleW), _f8b, Ink, tx, sy + 14);

                var cells = new[]
                {
                    ("SÜRÜM", sheet.Label), ("MODEL", sheet.ModelName), ("DURUM", sheet.State), ("MODELE GÖRE", sheet.Freshness),
                    ("ÖLÇEK", drawing == null ? "—" : $"%{scale * 100:0}" + (rotate ? " · 90° çevrik" : string.Empty))
                };
                var weights = new[] { 0.14, 0.22, 0.22, 0.26, 0.16 };
                double cx = tx + titleW + 6, cellsW = sx + sw - cx;
                for (int c = 0; c < cells.Length; c++)
                {
                    double w = weights[c] * cellsW;
                    _g.DrawLine(new XPen(Ink, 0.4), cx, sy, cx, sy + stripH);
                    Text(cells[c].Item1, _f6, Muted, cx + 3, sy + 4);
                    var color = c == 3 && sheet.Stale ? Warn : Ink;
                    Text(Fit(cells[c].Item2, _f7, w - 6), _f7, color, cx + 3, sy + 14);
                    cx += w;
                }

                if (drawing == null)
                {
                    TextCentered("Bu resmin önizlemesi alınamadı. Orijinal çizim: " + sheet.Source, _f75, Muted, ax, ay + ah / 2 - 5, aw);
                }
                else if (!rotate)
                {
                    double dw = nw * scale, dh = nh * scale;
                    _g.DrawImage(drawing, ax + (aw - dw) / 2, ay + (ah - dh) / 2, dw, dh);
                }
                else
                {
                    // Saat yönünün tersine 90°: resmin üstü sayfanın soluna gelir (okumak için sayfa saat yönünde çevrilir).
                    double dw = nw * scale, dh = nh * scale;
                    var state = _g.Save();
                    _g.TranslateTransform(ax + aw / 2, ay + ah / 2);
                    _g.RotateTransform(-90);
                    _g.DrawImage(drawing, -dw / 2, -dh / 2, dw, dh);
                    _g.Restore(state);
                }
                PreviewOnlyNote(sheet, ax, ay + ah + 3, aw);
            }

            /// <summary>Her resim sayfasının altındaki uyarı: bu sayfa üretimde kullanılmaz.</summary>
            private void PreviewOnlyNote(DrawingSheet sheet, double x, double y, double width)
            {
                const string head = "SADECE ÖNİZLEME İÇİNDİR.";
                Text(head, _f75b, Warn, x, y);
                var w = _g.MeasureString(head, _f75b).Width;
                Text(Fit($"Üretim için orijinal teknik çizimleri kullanın ({sheet.Source}).", _f75, width - w - 4), _f75, Warn, x + w + 4, y);
            }

            // ── Yardımcılar ──
            private void Section(string title)
            {
                Ensure(30);
                _y += 2;
                _g.DrawRectangle(new XSolidBrush(Band), M, _y, PageW - 2 * M, 12);
                _g.DrawRectangle(new XSolidBrush(Accent), M, _y, 2.5, 12);
                Text(title.ToUpper(new CultureInfo("tr-TR")), _f6b, Ink, M + 7, _y + 2.6);
                _y += 15;
            }

            private void Empty(string text)
            {
                Text(text, _f7, Muted, M + 4, _y);
                _y += 14;
            }

            private void Table(string[] headers, double[] widths, IEnumerable<string[]> rows, Func<int, int, XColor?>? colorOf,
                int[]? monoCols = null, int wrapCol = -1)
            {
                double tw = PageW - 2 * M;
                var xs = new double[widths.Length];
                double acc = M;
                for (int i = 0; i < widths.Length; i++)
                {
                    xs[i] = acc;
                    acc += widths[i] * tw;
                }

                void Header()
                {
                    for (int i = 0; i < headers.Length; i++)
                        Text(headers[i], _f6, Muted, xs[i] + 2, _y);
                    _y += 9;
                    Line(M, _y, M + tw, _y, Ink, 0.5);
                    _y += 2;
                }

                Ensure(24);
                Header();
                int r = 0;
                foreach (var row in rows)
                {
                    // Satır yüksekliği: kaydırılan sütun birden fazla satır olabilir (en fazla 3).
                    var wrapped = wrapCol >= 0 && wrapCol < row.Length
                        ? Wrap(row[wrapCol] ?? string.Empty, _f7, widths[wrapCol] * tw - 4).Take(3).ToList()
                        : null;
                    double h = 10.5 + (wrapped != null ? Math.Max(0, wrapped.Count - 1) * 8.5 : 0);
                    if (_y + h > Bottom)
                    {
                        NewPage();
                        Header();
                    }
                    for (int c = 0; c < row.Length && c < xs.Length; c++)
                    {
                        bool mono = monoCols != null && monoCols.Contains(c);
                        var font = mono ? _mono : _f7;
                        var color = colorOf?.Invoke(r, c) ?? Ink;
                        if (c == wrapCol && wrapped != null)
                        {
                            for (int k = 0; k < wrapped.Count; k++)
                                Text(wrapped[k], font, color, xs[c] + 2, _y + 1.5 + k * 8.5);
                        }
                        else
                        {
                            Text(Fit(row[c] ?? string.Empty, font, widths[c] * tw - 4), font, color, xs[c] + 2, _y + 1.5);
                        }
                    }
                    _y += h;
                    Line(M, _y, M + tw, _y, Rule, 0.3);
                    r++;
                }
                _y += 8;
            }

            private void Text(string s, XFont f, XColor c, double x, double y) =>
                _g.DrawString(s ?? string.Empty, f, new XSolidBrush(c), new XRect(x, y, 10000, 100), XStringFormats.TopLeft);

            private void TextCentered(string s, XFont f, XColor c, double x, double y, double w)
            {
                var size = _g.MeasureString(s, f);
                Text(s, f, c, x + (w - size.Width) / 2, y);
            }

            private void Line(double x1, double y1, double x2, double y2, XColor c, double width) =>
                _g.DrawLine(new XPen(c, width), x1, y1, x2, y2);

            private string Fit(string s, XFont f, double width)
            {
                s = (s ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ');
                if (_g.MeasureString(s, f).Width <= width)
                    return s;
                while (s.Length > 1 && _g.MeasureString(s + "…", f).Width > width)
                    s = s.Substring(0, s.Length - 1);
                return s + "…";
            }

            private List<string> Wrap(string s, XFont f, double width)
            {
                var result = new List<string>();
                foreach (var para in (s ?? string.Empty).Replace("\r", string.Empty).Split('\n'))
                {
                    var line = string.Empty;
                    foreach (var word in para.Split(' '))
                    {
                        var candidate = line.Length == 0 ? word : line + " " + word;
                        if (_g.MeasureString(candidate, f).Width <= width || line.Length == 0)
                            line = candidate;
                        else
                        {
                            result.Add(line);
                            line = word;
                        }
                    }
                    result.Add(Fit(line, f, width));
                }
                return result;
            }

            private static string SizeText(long bytes) =>
                bytes >= 1024 * 1024 ? (bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
                                     : Math.Max(1, bytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB";
        }
    }
}
