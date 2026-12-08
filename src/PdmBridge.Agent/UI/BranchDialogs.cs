using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using PdmBridge.Core.Vault;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>Ortak iskelet: üstte açıklama, ortada alanlar, altta Tamam/Vazgeç.</summary>
    internal abstract class BranchDialogBase : Form
    {
        protected readonly TableLayoutPanel Fields;
        protected readonly Button OkButton;
        private readonly Label _intro;

        protected BranchDialogBase(string title, string explanation, string okText)
        {
            HoverTips.Install(this);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = title;
            Font = new Font("Segoe UI", 9F);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            Width = 560;

            var intro = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = false,
                Padding = new Padding(14, 12, 14, 6),
                Text = explanation
            };
            _intro = intro;

            Fields = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2,
                Padding = new Padding(14, 4, 14, 4)
            };
            Fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            Fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 46,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(12, 8, 12, 6)
            };
            var cancel = new Button { Text = "Vazgeç", DialogResult = DialogResult.Cancel, AutoSize = true };
            OkButton = new Button { Text = okText, AutoSize = true };
            OkButton.Click += (_, __) =>
            {
                var error = ValidateInput();
                if (error != null)
                {
                    MessageBox.Show(UiOwner.Of(this), error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(OkButton);

            Controls.Add(Fields);
            Controls.Add(intro);
            Controls.Add(buttons);
            AcceptButton = OkButton;
            CancelButton = cancel;
        }

        protected void AddField(string label, Control control)
        {
            control.Dock = DockStyle.Fill;
            control.Margin = new Padding(3, 4, 3, 4);
            Fields.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 8, 6, 0) });
            Fields.Controls.Add(control);
        }

        /// <summary>Etiketsiz, iki sütunu kaplayan satır.</summary>
        protected void AddWide(Control control)
        {
            control.Margin = new Padding(3, 8, 3, 2);
            if (!(control is CheckBox))
                control.Dock = DockStyle.Fill;
            Fields.Controls.Add(control);
            Fields.SetColumnSpan(control, 2);
        }

        /// <summary>Hata metni ya da geçerliyse null.</summary>
        protected virtual string? ValidateInput() => null;

        protected void FitHeight()
        {
            Load += (_, __) =>
            {
                // Açıklama metnine göre yükseklik (alt sınıf genişliği değiştirmiş olabilir; son genişlikle ölç).
                var size = TextRenderer.MeasureText(_intro.Text, Font,
                    new Size(ClientSize.Width - _intro.Padding.Horizontal, int.MaxValue), TextFormatFlags.WordBreak);
                _intro.Height = size.Height + _intro.Padding.Vertical + 4;
                int h = 0;
                foreach (Control c in Controls)
                    h += c.Height;
                ClientSize = new Size(ClientSize.Width, h + 8);
            };
        }
    }

    /// <summary>"Bu sürümden devam et": dal adı, not ve (montajda) parçaların güncel mi o tarihteki sürümde mi kalacağı.</summary>
    internal sealed class ContinueFromVersionDialog : BranchDialogBase
    {
        private readonly TextBox _label = new TextBox();
        private readonly TextBox _note = new TextBox();
        private readonly CheckBox? _keepChildrenCurrent;
        private readonly IReadOnlyList<ChildRevertPlanItem> _plan;

        public string BranchLabel => _label.Text.Trim();
        public string Note => _note.Text.Trim();
        /// <summary>Montajda: parçalar/alt montajlar da montajın o sürümündeki sürümlerine dönsün.</summary>
        public bool RevertChildren => _keepChildrenCurrent != null && _keepChildrenCurrent.Enabled && !_keepChildrenCurrent.Checked;

        /// <param name="plan">Montajda <see cref="BranchService.PlanChildRevertAsync"/> sonucu; parça değilse null.</param>
        /// <param name="otherUsers">Bir parçayı bu montaj dışında kullanan montajların adları (uyarı için).</param>
        public ContinueFromVersionDialog(string fileName, int sourceVersion, int currentVersion, bool isAssembly,
            IReadOnlyList<ChildRevertPlanItem>? plan = null, Func<ChildRevertPlanItem, IReadOnlyList<string>>? otherUsers = null)
            : base(
                "Bu sürümden devam et",
                $"{fileName} v{sourceVersion} içeriğine döndürülüp yeni sürüm (v{currentVersion + 1}) olarak yüklenecek.\n\n" +
                $"• Aradaki sürümler (v{sourceVersion + 1}–v{currentVersion}) silinmez; sürüm grafiğinde yan dal olarak kalır, " +
                "istenirse oradan da devam edilebilir.\n" +
                "• Dosya adı ve yeri değişmez; dosya işlemden sonra sizde check-out kalır.\n" +
                "• Check-in yapılmamış yerel değişiklikleriniz varsa ezilmeden önce yanına yedeklenir.\n" +
                (isAssembly
                    ? "• Montaj ve parçaları SOLIDWORKS'te açıksa önce kapatın."
                    : "• Dosya SOLIDWORKS'te açıksa önce kapatın."),
                $"v{sourceVersion}'ten devam et")
        {
            _plan = plan ?? (IReadOnlyList<ChildRevertPlanItem>)Array.Empty<ChildRevertPlanItem>();
            _label.PlaceholderText = "isteğe bağlı, ör. hafif gövde";
            _note.PlaceholderText = "isteğe bağlı, ör. v5'teki kaburgalar gereksiz çıktı";
            AddField("Dal adı:", _label);
            AddField("Not:", _note);

            if (isAssembly)
            {
                Width = 640;
                var toRevert = _plan.Where(i => i.Action == ChildRevertAction.Revert).ToList();
                var blocked = _plan.Where(i => i.Action == ChildRevertAction.Blocked).ToList();

                _keepChildrenCurrent = new CheckBox
                {
                    Text = "İçindeki parçalar güncel sürümlerinde devam etsin",
                    Checked = true,
                    AutoSize = true,
                    Font = new Font(Font, FontStyle.Bold)
                };
                var details = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    WordWrap = true,
                    BackColor = SystemColors.Window,
                    Height = 150,
                    Text = DescribePlan(sourceVersion, _plan, toRevert, blocked, otherUsers)
                };

                if (toRevert.Count == 0 && blocked.Count == 0)
                {
                    _keepChildrenCurrent.Enabled = false;
                    details.Height = 46;
                }

                void Sync()
                {
                    details.ForeColor = _keepChildrenCurrent.Checked ? SystemColors.GrayText : SystemColors.WindowText;
                }
                _keepChildrenCurrent.CheckedChanged += (_, __) => Sync();
                Sync();

                AddWide(_keepChildrenCurrent);
                AddWide(details);
            }
            FitHeight();
        }

        private static string DescribePlan(int sourceVersion, IReadOnlyList<ChildRevertPlanItem> plan, List<ChildRevertPlanItem> toRevert, List<ChildRevertPlanItem> blocked,
            Func<ChildRevertPlanItem, IReadOnlyList<string>>? otherUsers)
        {
            var nl = Environment.NewLine;
            if (toRevert.Count == 0 && blocked.Count == 0)
            {
                if (plan.Count == 0)
                {
                    return $"v{sourceVersion} ve önceki sürümler için parça listesi kaydı yok (montaj bu sürümlerde SOLIDWORKS görev " +
                           "panelinden check-in yapılmamış); yalnızca montaj dosyası geri alınabilir.";
                }
                var stays = plan.Where(i => i.Action == ChildRevertAction.StaysCurrent).ToList();
                return stays.Count == 0
                    ? $"Parçalar v{sourceVersion} tarihinden beri değişmemiş; geri alınacak parça yok."
                    : $"Geri alınabilecek parça yok: " +
                      string.Join("; ", stays.Select(s => $"{Path.GetFileName(s.RelativePath)} ({s.Reason})")) + ".";
            }

            var lines = new List<string>
            {
                "İşaretliyken: yalnızca montaj dosyası (yerleşim, mate'ler) geri alınır; parçalar bugünkü halleriyle kalır.",
                $"İşareti kaldırırsanız şu dosyalar da v{sourceVersion} tarihindeki sürümlerine döner (her biri yeni sürüm olarak " +
                "yüklenir, sizde check-out kalır):",
                string.Empty
            };
            if (plan.Any(i => i.ByDate))
            {
                lines.Insert(2, $"(Montajın v{sourceVersion} sürümü parça listesi olmadan check-in yapılmış; parçaların o tarihteki " +
                                "sürümleri kendi geçmişlerinden bulundu.)");
            }
            foreach (var i in toRevert)
            {
                lines.Add($"• {Path.GetFileName(i.RelativePath)}: v{i.CurrentVersion} → v{i.RecordedVersion} içeriği");
                var others = otherUsers?.Invoke(i) ?? Array.Empty<string>();
                if (others.Count > 0)
                {
                    lines.Add($"    ⚠ Başka montajlarda da kullanılıyor: {string.Join(", ", others)}. Onlar da bu eski hali görür " +
                              "ve \"güncellenmeli\" olur; etkilenmesinler istiyorsanız parça için \"yeni dosya oluştur\" kullanın.");
                }
            }
            foreach (var b in blocked)
                lines.Add($"⛔ {Path.GetFileName(b.RelativePath)}: {b.Reason}");
            foreach (var s in plan.Where(i => i.Action == ChildRevertAction.StaysCurrent))
                lines.Add($"– {Path.GetFileName(s.RelativePath)}: güncel kalır ({s.Reason})");
            return string.Join(nl, lines);
        }

        protected override string? ValidateInput()
        {
            if (!RevertChildren)
                return null;
            var blocked = _plan.Where(i => i.Action == ChildRevertAction.Blocked).ToList();
            if (blocked.Count == 0)
                return null;
            return "Şu dosyalar eski sürümlerine döndürülemiyor:\n" +
                   string.Join("\n", blocked.Select(b => $"• {Path.GetFileName(b.RelativePath)}: {b.Reason}")) +
                   "\n\nYa bu engelleri kaldırın ya da \"parçalar güncel sürümlerinde devam etsin\" kutusunu işaretleyin.";
        }
    }

    /// <summary>"Bu sürümden yeni dosya oluştur": hedef klasör, yeni ad ve not.</summary>
    internal sealed class ForkFromVersionDialog : BranchDialogBase
    {
        private readonly ComboBox _folder = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _name = new TextBox();
        private readonly TextBox _note = new TextBox();
        private readonly string _extension;
        private readonly HashSet<string> _existingNames;

        public string TargetRelativePath => _folder.SelectedItem + "/" + FileName;
        public string Note => _note.Text.Trim();
        private string FileName
        {
            get
            {
                var n = _name.Text.Trim();
                return n.EndsWith(_extension, StringComparison.OrdinalIgnoreCase) ? n : n + _extension;
            }
        }

        public ForkFromVersionDialog(string sourceRelativePath, int sourceVersion, IReadOnlyList<string> folders, IEnumerable<string> existingFileNames)
            : base(
                "Bu sürümden yeni dosya oluştur",
                $"{Path.GetFileName(sourceRelativePath)} v{sourceVersion}, yeni adla ayrı bir dosya olarak kasaya eklenecek.\n\n" +
                "Bunu iki tasarım aynı anda yaşayacaksa (ör. A ve B alternatifleri farklı montajlarda) kullanın. Sadece eski bir " +
                "sürüme dönmek istiyorsanız \"Bu sürümden devam et\" daha temizdir.\n\n" +
                "• Kaynak dosyaya dokunulmaz; iki dosyanın geçmişine de bağlantı yazılır.\n" +
                "• Yeni dosya sizde check-out olarak oluşturulur.\n" +
                "• SOLIDWORKS aynı adlı iki dosyayı birlikte açamadığı için ad kasada benzersiz olmalı.",
                "Oluştur")
        {
            _extension = Path.GetExtension(sourceRelativePath);
            _existingNames = new HashSet<string>(existingFileNames, StringComparer.OrdinalIgnoreCase);

            var sourceFolder = Path.GetDirectoryName(sourceRelativePath.Replace('/', '\\'))?.Replace('\\', '/') ?? string.Empty;
            foreach (var f in folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                _folder.Items.Add(f);
            if (!_folder.Items.Contains(sourceFolder) && sourceFolder.Length > 0)
                _folder.Items.Insert(0, sourceFolder);
            _folder.SelectedItem = sourceFolder;
            if (_folder.SelectedIndex < 0 && _folder.Items.Count > 0)
                _folder.SelectedIndex = 0;

            // Öneri: ad_B, ad_C … (kasada olmayan ilk harf).
            var baseName = Path.GetFileNameWithoutExtension(sourceRelativePath);
            var suggestion = baseName + "_B";
            for (char ch = 'B'; ch <= 'Z'; ch++)
            {
                suggestion = $"{baseName}_{ch}";
                if (!_existingNames.Contains(suggestion + _extension))
                    break;
            }
            _name.Text = suggestion;
            _note.PlaceholderText = "isteğe bağlı, ör. kaynaklı gövde alternatifi";

            AddField("Klasör:", _folder);
            AddField($"Yeni ad ({_extension}):", _name);
            AddField("Not:", _note);
            FitHeight();
            Shown += (_, __) => { _name.Focus(); _name.SelectAll(); };
        }

        protected override string? ValidateInput()
        {
            if (_folder.SelectedItem == null)
                return "Bir klasör seçin.";
            var name = Path.GetFileNameWithoutExtension(FileName);
            if (string.IsNullOrWhiteSpace(name) || FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return "Geçerli bir dosya adı girin.";
            if (_existingNames.Contains(FileName))
                return $"Kasada zaten '{FileName}' adlı bir dosya var. SOLIDWORKS aynı adlı dosyaları birlikte açamadığı için farklı bir ad seçin.";
            return null;
        }
    }
}
