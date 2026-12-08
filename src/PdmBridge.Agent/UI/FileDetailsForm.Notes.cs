using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Detaylar → Notlar: kontrolden dönen (reddedilen) sürümlerin notları ve herkesin elle eklediği notlar. Red notlarında
    /// yazanın adı gösterilmez; elle eklenen notlarda gösterilir. Elle eklenen not dosyanın geçmişine "Note" olayı olarak yazılır.
    /// </summary>
    internal sealed partial class FileDetailsForm
    {
        /// <summary>Elle eklenen notun geçmişteki olay türü.</summary>
        internal const string ManualNoteEvent = "Note";

        private TabPage _tabNotes = null!;
        private DataGridView _notesGrid = null!;
        private Label _notesStatus = null!;
        private Button _btnAddNote = null!;
        private string? _notesLoadedKey;
        private int _notesRequest;

        private TabPage BuildNotesTab()
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(0, 4, 0, 0), WrapContents = false };
            _btnAddNote = new Button { Text = "+ Not ekle…", AutoSize = true, Height = 26, Margin = new Padding(0, 0, 10, 0) };
            _btnAddNote.Click += async (_, __) => await AddNoteAsync();
            HoverTips.SetStatic(_btnAddNote, "Bu dosyaya not ekleyin (ör. üretim notu, dikkat edilecek nokta). Herkes görür; adınızla kaydedilir.");
            _notesStatus = new Label
            {
                AutoSize = true,
                Margin = new Padding(0, 6, 0, 0),
                ForeColor = Color.FromArgb(90, 90, 90)
            };
            bar.Controls.Add(_btnAddNote);
            bar.Controls.Add(_notesStatus);

            _notesGrid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None
            };
            _notesGrid.Columns.Add("When", "Tarih");
            _notesGrid.Columns.Add("Ver", "Sürüm");
            _notesGrid.Columns.Add("Kind", "Tür");
            _notesGrid.Columns.Add("Who", "Yazan");
            _notesGrid.Columns.Add("Note", "Not");
            _notesGrid.Columns["When"]!.FillWeight = 60;
            _notesGrid.Columns["Ver"]!.FillWeight = 50;
            _notesGrid.Columns["Kind"]!.FillWeight = 55;
            _notesGrid.Columns["Who"]!.FillWeight = 60;
            _notesGrid.Columns["Note"]!.FillWeight = 280;
            _notesGrid.Columns["Note"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _notesGrid.DefaultCellStyle.Padding = new Padding(2, 4, 2, 4);

            _tabNotes = new TabPage("Notlar") { Padding = new Padding(10, 4, 10, 4) };
            _tabNotes.Controls.Add(_notesGrid);
            _tabNotes.Controls.Add(bar);
            return _tabNotes;
        }

        private void UpdateNotesTabTitle()
        {
            var f = _file;
            // Dosya reddedilmiş ve henüz tekrar gönderilmemişse sekme başlığı uyarır.
            _tabNotes.Text = f != null && !string.IsNullOrEmpty(f.RejectedFor) ? "Notlar ⚠" : "Notlar";
            _btnAddNote.Enabled = f != null && !string.IsNullOrEmpty(f.FileId);
        }

        private async Task EnsureNotesLoadedAsync()
        {
            var f = _file;
            var remote = _runtime.Remote;
            if (f == null || string.IsNullOrEmpty(f.FileId) || remote == null)
            {
                _notesGrid.Rows.Clear();
                _notesStatus.Text = "Dosya henüz kasada değil.";
                return;
            }
            var key = f.FileId + "|" + f.Version + "|" + f.State + "|" + f.RejectedFor;
            if (key == _notesLoadedKey)
                return;
            _notesLoadedKey = key;
            int request = ++_notesRequest;
            _notesStatus.Text = "Notlar yükleniyor…";

            List<HistoryEntry> notes;
            try
            {
                var history = await remote.GetHistoryAsync(f.FileId, CancellationToken.None);
                notes = AllNotes(history);
            }
            catch (Exception ex)
            {
                if (request != _notesRequest || IsDisposed)
                    return;
                PdmLog.Warn($"Notlar yüklenemedi: {f.RelativePath}", ex);
                _notesStatus.Text = "Notlar yüklenemedi: " + ex.Message;
                _notesLoadedKey = null;
                return;
            }
            if (request != _notesRequest || IsDisposed)
                return;

            _notesGrid.Rows.Clear();
            foreach (var n in notes)
            {
                bool manual = n.EventType == ManualNoteEvent;
                int idx = _notesGrid.Rows.Add(
                    n.TimestampUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture),
                    $"Rev {n.Revision} · v{n.Version}",
                    manual ? "✎ Not" : n.AutoRejected ? "↩ Otomatik red" : "↩ Red",
                    manual ? (string.IsNullOrEmpty(n.UserDisplayName) ? n.UserEmail : n.UserDisplayName) : "—",
                    string.IsNullOrWhiteSpace(n.Comment) ? "(not yazılmamış)" : n.Comment);
                var kind = _notesGrid.Rows[idx].Cells["Kind"];
                if (manual)
                    kind.Style.ForeColor = Color.FromArgb(30, 90, 160);
                else if (n.AutoRejected)
                    kind.Style.ForeColor = Color.FromArgb(170, 110, 0);
            }

            int rejections = notes.Count(n => n.EventType != ManualNoteEvent);
            _notesStatus.Text = notes.Count == 0
                ? "Not yok."
                : !string.IsNullOrEmpty(f.RejectedFor)
                    ? $"⚠ Dosya kontrolden geri döndü; en üstteki red notunu düzeltip tekrar kontrole gönderin. ({notes.Count} not)"
                    : $"{notes.Count} not ({rejections} kontrolden geri dönüş, {notes.Count - rejections} elle eklenen).";
            _notesStatus.ForeColor = !string.IsNullOrEmpty(f.RejectedFor) ? Color.FromArgb(170, 60, 20) : Color.FromArgb(90, 90, 90);
            _tabNotes.Text = notes.Count == 0 ? "Notlar" : (!string.IsNullOrEmpty(f.RejectedFor) ? $"Notlar ⚠ ({notes.Count})" : $"Notlar ({notes.Count})");
        }

        private async Task AddNoteAsync()
        {
            var f = _file;
            var remote = _runtime.Remote;
            if (f == null || string.IsNullOrEmpty(f.FileId) || remote == null)
                return;

            string text;
            using (var dlg = new AddNoteDialog(Path.GetFileName(f.RelativePath), f.Version))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;
                text = dlg.NoteText;
            }

            var me = _runtime.CurrentUser;
            _btnAddNote.Enabled = false;
            _notesStatus.Text = "⏳ Not kaydediliyor…";
            try
            {
                await remote.AppendHistoryAsync(f.FileId, new HistoryEntry
                {
                    TimestampUtc = remote.ServerUtcNow,
                    EventType = ManualNoteEvent,
                    Version = f.Version,
                    Revision = f.Revision,
                    FromState = f.State,
                    ToState = f.State,
                    UserEmail = me.Email,
                    UserDisplayName = me.EffectiveName,
                    Comment = text
                }, CancellationToken.None);
                PdmLog.Info($"Not eklendi: {f.RelativePath} ({me.Email})");
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Not eklenemedi: {f.RelativePath}", ex);
                MessageBox.Show(UiOwner.Of(this), "Not kaydedilemedi:\n" + ex.Message, "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _btnAddNote.Enabled = true;
            }
            _notesLoadedKey = null;
            await EnsureNotesLoadedAsync();
        }

        /// <summary>Notlar sekmesindekiler: red notları ve elle eklenen notlar, en yenisi üstte.</summary>
        internal static List<HistoryEntry> AllNotes(IEnumerable<HistoryEntry> history) =>
            history
                .Where(h => h.EventType == ManualNoteEvent ||
                            (h.EventType == "StateTransition" && h.FromState == WorkflowState.Kontrolde &&
                             h.ToState == WorkflowState.Calismada))
                .OrderByDescending(h => h.TimestampUtc)
                .ToList();

        /// <summary>Kontrolden Çalışmada'ya dönüşler (elle ya da otomatik red), en yenisi üstte.</summary>
        internal static List<HistoryEntry> ReviewNotes(IEnumerable<HistoryEntry> history) =>
            history
                .Where(h => h.EventType == "StateTransition" && h.FromState == WorkflowState.Kontrolde &&
                            h.ToState == WorkflowState.Calismada)
                .OrderByDescending(h => h.TimestampUtc)
                .ToList();
    }

    /// <summary>Elle not ekleme.</summary>
    internal sealed class AddNoteDialog : Form
    {
        private readonly TextBox _text;
        public string NoteText => _text.Text.Trim();

        public AddNoteDialog(string fileName, int version)
        {
            HoverTips.Install(this);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9F);
            Text = "Not ekle — " + fileName;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(460, 230);

            var lbl = new Label
            {
                Location = new Point(12, 10),
                Size = new Size(436, 34),
                Text = $"{fileName} (v{version}) için not. Herkes görür; adınızla ve bu sürümle kaydedilir. Sonradan silinemez."
            };
            _text = new TextBox
            {
                Location = new Point(12, 48),
                Size = new Size(436, 132),
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                AcceptsReturn = true
            };
            var ok = new Button { Text = "Kaydet", Location = new Point(282, 190), Size = new Size(80, 30) };
            var cancel = new Button { Text = "Vazgeç", DialogResult = DialogResult.Cancel, Location = new Point(368, 190), Size = new Size(80, 30) };
            ok.Click += (_, __) =>
            {
                if (NoteText.Length == 0)
                {
                    MessageBox.Show(UiOwner.Of(this), "Not boş olamaz.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            Controls.AddRange(new Control[] { lbl, _text, ok, cancel });
            CancelButton = cancel;
        }
    }
}
