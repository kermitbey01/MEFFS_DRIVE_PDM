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

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Detaylar → Notlar: kontrolden dönen (reddedilen) sürümlerin notları. Notu kimin yazdığı gösterilmez; yalnızca tarih,
    /// sürüm ve açıklama. Otomatik redlerde hangi alt dosya yüzünden olduğu yazar.
    /// </summary>
    internal sealed partial class FileDetailsForm
    {
        private TabPage _tabNotes = null!;
        private DataGridView _notesGrid = null!;
        private Label _notesStatus = null!;
        private string? _notesLoadedKey;
        private int _notesRequest;

        private TabPage BuildNotesTab()
        {
            _notesStatus = new Label
            {
                Dock = DockStyle.Top,
                Height = 28,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(90, 90, 90)
            };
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
            _notesGrid.Columns.Add("Note", "Not");
            _notesGrid.Columns["When"]!.FillWeight = 60;
            _notesGrid.Columns["Ver"]!.FillWeight = 50;
            _notesGrid.Columns["Kind"]!.FillWeight = 55;
            _notesGrid.Columns["Note"]!.FillWeight = 300;
            _notesGrid.Columns["Note"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _notesGrid.DefaultCellStyle.Padding = new Padding(2, 4, 2, 4);

            _tabNotes = new TabPage("Notlar") { Padding = new Padding(10, 4, 10, 4) };
            _tabNotes.Controls.Add(_notesGrid);
            _tabNotes.Controls.Add(_notesStatus);
            return _tabNotes;
        }

        private void UpdateNotesTabTitle()
        {
            var f = _file;
            // Dosya reddedilmiş ve henüz tekrar gönderilmemişse sekme başlığı uyarır.
            _tabNotes.Text = f != null && !string.IsNullOrEmpty(f.RejectedFor) ? "Notlar ⚠" : "Notlar";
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
                notes = ReviewNotes(history);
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
                int idx = _notesGrid.Rows.Add(
                    n.TimestampUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture),
                    $"Rev {n.Revision} · v{n.Version}",
                    n.AutoRejected ? "↩ Otomatik red" : "↩ Red",
                    string.IsNullOrWhiteSpace(n.Comment) ? "(not yazılmamış)" : n.Comment);
                if (n.AutoRejected)
                    _notesGrid.Rows[idx].Cells["Kind"].Style.ForeColor = Color.FromArgb(170, 110, 0);
            }
            _notesStatus.Text = notes.Count == 0
                ? "Bu dosya hiç kontrolden geri dönmemiş."
                : !string.IsNullOrEmpty(f.RejectedFor)
                    ? $"⚠ Dosya kontrolden geri döndü; en üstteki notu düzeltip tekrar kontrole gönderin. ({notes.Count} not)"
                    : $"Kontrolden geri dönüş notları ({notes.Count}). Notu yazanın adı gösterilmez.";
            _notesStatus.ForeColor = !string.IsNullOrEmpty(f.RejectedFor) ? Color.FromArgb(170, 60, 20) : Color.FromArgb(90, 90, 90);
            _tabNotes.Text = notes.Count == 0 ? "Notlar" : (!string.IsNullOrEmpty(f.RejectedFor) ? $"Notlar ⚠ ({notes.Count})" : $"Notlar ({notes.Count})");
        }

        /// <summary>Kontrolden Çalışmada'ya dönüşler (elle ya da otomatik red), en yenisi üstte.</summary>
        internal static List<HistoryEntry> ReviewNotes(IEnumerable<HistoryEntry> history) =>
            history
                .Where(h => h.EventType == "StateTransition" && h.FromState == WorkflowState.Kontrolde &&
                            h.ToState == WorkflowState.Calismada)
                .OrderByDescending(h => h.TimestampUtc)
                .ToList();
    }
}
